using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace OpenSlideSharp.Web;

/// <summary>A directory the open dialog can browse to.</summary>
public sealed record BrowseFolder(string Name, string Path);

/// <summary>A slide the open dialog can open, with the format OpenSlide detects.</summary>
public sealed record BrowseSlide(string Name, string Path, long Size, string? Format);

/// <summary>What the open dialog shows for one directory.</summary>
/// <param name="Path">The directory shown.</param>
/// <param name="Parent">Its parent, or <see langword="null"/> at a root.</param>
/// <param name="Roots">The roots of the drives of this machine, to jump to.</param>
/// <param name="Directories">The visible subdirectories, by name.</param>
/// <param name="Slides">The files OpenSlide recognizes as slides, by name.</param>
/// <param name="Truncated">True when there are more directories or slides than the response lists.</param>
public sealed record BrowseResult(
    string Path,
    string? Parent,
    IReadOnlyList<string> Roots,
    IReadOnlyList<BrowseFolder> Directories,
    IReadOnlyList<BrowseSlide> Slides,
    bool Truncated);

/// <summary>The slide to open by its path on this machine, from the open dialog.</summary>
/// <param name="Path">The path of the slide file.</param>
public sealed record OpenSlideRequest(string? Path);

/// <summary>
/// The endpoints behind the open dialog: browse the machine for slides, open one by its path, upload one from the
/// browser, and remove one from the <see cref="SlideLibrary"/>.
/// </summary>
/// <remarks>
/// <para>
/// These endpoints read and open any file of the machine that OpenSlide can read, and they take uploads of any
/// size, so they are meant for the local viewer this sample is: it listens on <c>127.0.0.1</c> unless told
/// otherwise. Do not expose them to an untrusted network.
/// </para>
/// <para>
/// Each upload is one file in a <c>file</c> part of a <c>multipart/form-data</c> body. The file is streamed into a
/// temporary directory of the <see cref="SlideLibrary"/>, without a size limit, and dropped when the library
/// removes it or the app stops.
/// </para>
/// </remarks>
public static class OpenEndpoints
{
    private const int MaxDirectories = 500;
    private const int MaxSlides = 500;

    /// <summary>Maps the endpoints of the open dialog.</summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <returns>The endpoint route builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> is <see langword="null"/>.</exception>
    public static IEndpointRouteBuilder MapOpenSlides(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/browse", Browse);
        endpoints.MapPost("/api/open", Open);
        endpoints.MapPost("/api/upload", Upload);
        endpoints.MapDelete("/api/slides/{name}", Remove);
        return endpoints;
    }

    /// <summary>Lists the subdirectories and slides of a directory of this machine.</summary>
    private static IResult Browse(HttpContext context)
    {
        string? requested = context.Request.Query["path"];
        string path;
        try
        {
            path = Path.GetFullPath(string.IsNullOrWhiteSpace(requested) ? StartDirectory() : requested);
            if (File.Exists(path))
            {
                // The dialog also accepts a slide path: it then browses the directory the slide is in.
                path = Path.GetDirectoryName(path) ?? path;
            }
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Results.BadRequest(new { error = e.Message });
        }

        if (!Directory.Exists(path))
        {
            return Results.BadRequest(new { error = $"'{path}' is not a directory on this machine." });
        }

        var directories = new List<BrowseFolder>();
        var slides = new List<BrowseSlide>();
        bool truncated = false;
        try
        {
            var entries = new DirectoryInfo(path).GetFileSystemInfos()
                .Where(entry => (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .OrderBy(entry => entry is not DirectoryInfo)
                .ThenBy(entry => entry.Name, StringComparer.Ordinal);

            foreach (FileSystemInfo entry in entries)
            {
                if (entry is DirectoryInfo)
                {
                    if (directories.Count == MaxDirectories)
                    {
                        truncated = true;
                        continue;
                    }

                    directories.Add(new BrowseFolder(entry.Name, entry.FullName));
                    continue;
                }

                if (slides.Count == MaxSlides)
                {
                    truncated = true;
                    break; // directories come first, so only slides are left
                }

                string? format;
                try
                {
                    format = OpenSlide.DetectFormat(entry.FullName);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    continue;
                }

                if (format is not null)
                {
                    long size = 0;
                    try
                    {
                        size = ((FileInfo)entry).Length;
                    }
                    catch (IOException)
                    {
                        // A file that vanished or cannot be read is listed without a size.
                    }

                    slides.Add(new BrowseSlide(entry.Name, entry.FullName, size, format));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Results.BadRequest(new { error = e.Message });
        }

        string? parent = Directory.GetParent(path)?.FullName;
        return Results.Ok(new BrowseResult(path, parent, Roots(), directories, slides, truncated));
    }

    /// <summary>Adds a slide of this machine to the library.</summary>
    private static IResult Open(OpenSlideRequest request, HttpContext context, SlideLibrary library)
    {
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            return Results.BadRequest(new { error = "Give the path of a slide." });
        }

        try
        {
            return Results.Ok(Describe(library.Open(request.Path, SlideSource.LocalFile), context));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Results.BadRequest(new { error = e.Message });
        }
    }

    /// <summary>Adds a slide uploaded from the browser to the library.</summary>
    private static async Task<IResult> Upload(HttpContext context, SlideLibrary library)
    {
        if (!context.Request.HasFormContentType
            || !MediaTypeHeaderValue.TryParse(context.Request.ContentType, out MediaTypeHeaderValue? contentType)
            || StringSegment.IsNullOrEmpty(contentType.Boundary))
        {
            return Results.BadRequest(new { error = "Send the slide as a file part of a multipart/form-data body." });
        }

        // Kestrel rejects bodies over 30 MB by default; a whole-slide image is usually much larger.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = null;
        }

        string boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value!;
        var reader = new MultipartReader(boundary, context.Request.Body);
        CancellationToken cancellationToken = context.RequestAborted;

        while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out ContentDispositionHeaderValue? disposition)
                || (StringSegment.IsNullOrEmpty(disposition.FileName) && StringSegment.IsNullOrEmpty(disposition.FileNameStar)))
            {
                continue;
            }

            string fileName = Path.GetFileName((disposition.FileName.HasValue ? disposition.FileName : disposition.FileNameStar).Value!.Trim().Trim('"'));
            if (fileName.Length == 0)
            {
                fileName = "slide";
            }

            string path = library.CreateUploadPath(fileName);
            bool kept = false;
            try
            {
                await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    await section.Body.CopyToAsync(file, cancellationToken);
                }

                if (new FileInfo(path).Length == 0)
                {
                    return Results.BadRequest(new { error = "The uploaded file is empty." });
                }

                OpenedSlide slide = library.Open(path, SlideSource.Upload, fileName);
                kept = true;
                return Results.Ok(Describe(slide, context));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = e.Message });
            }
            finally
            {
                if (!kept)
                {
                    TryDelete(path);
                }
            }
        }

        return Results.BadRequest(new { error = "The body has no file." });
    }

    /// <summary>Removes a slide from the library, with its uploaded copy.</summary>
    private static IResult Remove(string name, SlideLibrary library) =>
        library.Remove(name) ? Results.NoContent() : Results.NotFound();

    // What the dialog needs after opening a slide: the page to go to.
    private static object Describe(OpenedSlide slide, HttpContext context) => new
    {
        name = slide.Name,
        displayName = slide.DisplayName,
        url = (context.Request.PathBase.Value ?? string.Empty) + "/slide/" + Uri.EscapeDataString(slide.Name),
    };

    private static string StartDirectory()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(home) ? Path.GetPathRoot(Environment.CurrentDirectory) ?? "." : home;
    }

    private static IReadOnlyList<string> Roots()
    {
        var roots = new List<string>();
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.IsReady)
                    {
                        roots.Add(drive.RootDirectory.FullName);
                    }
                }
                catch (IOException)
                {
                    // A drive that cannot be read is not offered.
                }
            }
        }
        catch (IOException)
        {
            // Without drives, the dialog still starts at the user's home directory.
        }

        return roots;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The library logs a warning for the copies it keeps; a partial upload that stays is no worse.
        }
    }
}
