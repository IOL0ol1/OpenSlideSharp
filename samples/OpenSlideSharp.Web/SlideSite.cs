using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenSlideSharp.AspNetCore;

namespace OpenSlideSharp.Web;

/// <summary>One entry of the slide listing: a directory with children, or a slide with a URL path.</summary>
public sealed record SlideNode(string Name, string? UrlPath, IReadOnlyList<SlideNode> Children);

/// <summary>What the slide page shows about one slide.</summary>
public sealed record SlideView(
    string Name,
    string DisplayName,
    string FilePath,
    string DeepZoomUrl,
    string Mpp,
    IReadOnlyList<KeyValuePair<string, string>> Associated,
    IReadOnlyList<KeyValuePair<string, string>> Properties,
    string OmeZarrUrl,
    string VizarrUrl);

/// <summary>The viewer partial: the slide it shows, and the other slides of the session to switch to.</summary>
public sealed record ViewerModel(SlideView Slide, IReadOnlyList<OpenedSlide> Others);

/// <summary>
/// The slides this app serves: the file or directory given as <c>SlidePath</c>, if any, plus everything opened in
/// the session through <see cref="SlideLibrary"/>. It is the <see cref="ISlideResolver"/> of both endpoints.
/// </summary>
/// <remarks>
/// <para>
/// Without a <c>SlidePath</c> the app starts with no slides and the pages open them. With a file, that slide is
/// served as <c>slide</c>; with a directory, every slide below it is served under its relative path. Slides opened
/// in the session are served alongside, as <c>slide-1</c>, <c>slide-2</c>, ….
/// </para>
/// <para>
/// A library name is tried first, so it wins over a file of the same name under the directory. A slide file is
/// always named with an extension, and a library name never is, so the two cannot collide in practice.
/// </para>
/// </remarks>
public sealed class SlideSite : ISlideResolver
{
    /// <summary>The fixed <c>{slide}</c> name in single-slide mode.</summary>
    public const string SingleName = "slide";

    private const int MaxListingDepth = 32;
    private static readonly TimeSpan ListingLifetime = TimeSpan.FromSeconds(60);

    private readonly SlideCache _cache;
    private readonly SlideLibrary _library;
    private readonly ISlideResolver? _root;
    private readonly string? _rootDirectory;
    private readonly object _listingLock = new();
    private IReadOnlyList<SlideNode>? _listing;
    private DateTimeOffset _listingTime;

    /// <summary>
    /// Resolves <c>SlidePath</c> from the configuration: nothing, a file (single-slide mode) or a directory
    /// (directory mode).
    /// </summary>
    /// <exception cref="InvalidOperationException">The options are not valid.</exception>
    /// <exception cref="FileNotFoundException"><c>SlidePath</c> is neither a file nor a directory.</exception>
    public SlideSite(IConfiguration configuration, SlideCache cache, SlideLibrary library)
    {
        _cache = cache;
        _library = library;
        string? path = configuration["SlidePath"];
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        path = Path.GetFullPath(path);
        if (File.Exists(path))
        {
            _root = new SingleSlideResolver(path, SingleName);
        }
        else if (Directory.Exists(path))
        {
            _root = new DirectorySlideResolver(path);
            _rootDirectory = path;
        }
        else
        {
            throw new FileNotFoundException($"SlidePath '{path}' is neither a file nor a directory.");
        }
    }

    /// <summary>True when one slide is served as <see cref="SingleName"/> and the index shows it.</summary>
    public bool IsSingle => _root is SingleSlideResolver;

    /// <summary>The slides below the directory, as a tree. Cached for 60 seconds.</summary>
    public IReadOnlyList<SlideNode> GetListing()
    {
        if (_rootDirectory is null)
        {
            return [];
        }

        lock (_listingLock)
        {
            if (_listing is null || DateTimeOffset.UtcNow - _listingTime > ListingLifetime)
            {
                _listing = Scan(_rootDirectory, string.Empty, 0);
                _listingTime = DateTimeOffset.UtcNow;
            }

            return _listing;
        }
    }

    /// <summary>Describes a slide for the slide page, or returns null if it is not served or cannot be opened.</summary>
    public SlideView? Describe(string name, HttpRequest request)
    {
        if (!TryResolve(name, out string? file))
        {
            return null;
        }

        using SlideLease? lease = _cache.TryAcquire(file);
        if (lease is null)
        {
            return null;
        }

        OpenSlide slide = lease.Entry.Slide;
        string pathBase = request.PathBase.Value ?? string.Empty;
        string escaped = EscapePath(name);

        var associated = slide.AssociatedImages.Keys
            .Order(StringComparer.Ordinal)
            .Select(n => new KeyValuePair<string, string>(n, $"{pathBase}/dz/{escaped}/associated/{Uri.EscapeDataString(n)}.dzi"))
            .ToList();
        var properties = slide.Properties
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToList();

        string zarr = $"{request.Scheme}://{request.Host}{pathBase}/zarr/{escaped}.zarr/";
        return new SlideView(
            name,
            DisplayName(name, file),
            file,
            $"{pathBase}/dz/{escaped}.dzi",
            FormatMpp(slide.Properties),
            associated,
            properties,
            zarr,
            "https://hms-dbmi.github.io/vizarr/?source=" + Uri.EscapeDataString(zarr));
    }

    /// <inheritdoc/>
    /// <remarks>The slides opened in the session are tried first, then the file or directory of <c>SlidePath</c>.</remarks>
    public bool TryResolve(string urlPath, [NotNullWhen(true)] out string? filePath)
    {
        if (_library.TryResolve(urlPath, out filePath) || (_root is not null && _root.TryResolve(urlPath, out filePath)))
        {
            return true;
        }

        filePath = null;
        return false;
    }

    /// <summary>Escapes each segment of a <c>'/'</c> separated slide name for use in a URL.</summary>
    public static string EscapePath(string name) => string.Join('/', name.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Formats a file size for the pages: <c>512 B</c>, <c>1.4 MB</c>, <c>1.2 GB</c>.</summary>
    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? bytes.ToString(CultureInfo.InvariantCulture) + " B"
            : value.ToString("0.#", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    // What the page calls a slide: the name it was opened under, or the file name of the one slide of SlidePath.
    private string DisplayName(string name, string file)
    {
        if (_library.TryGet(name, out OpenedSlide? opened))
        {
            return opened.DisplayName;
        }

        return IsSingle ? Path.GetFileName(file) : name;
    }

    // The mean of the horizontal and vertical micrometers per pixel, or "0" when either is missing, as in the
    // Python examples.
    private static string FormatMpp(IReadOnlyDictionary<string, string> properties)
    {
        if (properties.TryGetValue(OpenSlideProperties.MppX, out string? x)
            && properties.TryGetValue(OpenSlideProperties.MppY, out string? y)
            && double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out double mppX)
            && double.TryParse(y, NumberStyles.Float, CultureInfo.InvariantCulture, out double mppY))
        {
            double mpp = (mppX + mppY) / 2;
            if (double.IsFinite(mpp) && mpp > 0)
            {
                return mpp.ToString("R", CultureInfo.InvariantCulture);
            }
        }

        return "0";
    }

    private IReadOnlyList<SlideNode> Scan(string directory, string urlPrefix, int depth)
    {
        var nodes = new List<SlideNode>();
        if (depth > MaxListingDepth)
        {
            return nodes;
        }

        List<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return nodes;
        }

        foreach (FileSystemInfo entry in entries)
        {
            string urlPath = urlPrefix + entry.Name;
            if (entry is DirectoryInfo)
            {
                // Links to directories are not followed: they could lead outside the root or loop.
                if (entry.LinkTarget is not null)
                {
                    continue;
                }

                IReadOnlyList<SlideNode> children = Scan(entry.FullName, urlPath + "/", depth + 1);
                if (children.Count > 0)
                {
                    nodes.Add(new SlideNode(entry.Name, null, children));
                }
            }
            else if (_root!.TryResolve(urlPath, out string? file) && OpenSlide.DetectFormat(file) is not null)
            {
                nodes.Add(new SlideNode(entry.Name, urlPath, []));
            }
        }

        return nodes;
    }
}
