using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenSlideSharp.AspNetCore;

namespace OpenSlideSharp.Web;

/// <summary>Where a slide in the <see cref="SlideLibrary"/> came from.</summary>
public enum SlideSource
{
    /// <summary>A file on the machine running the app, opened by its path.</summary>
    LocalFile,

    /// <summary>A file uploaded through the browser, copied to a temporary directory.</summary>
    Upload,
}

/// <summary>A slide opened in this session, as the pages and the endpoints see it.</summary>
/// <param name="Name">The <c>{slide}</c> part of the URLs: <c>slide-1</c>, <c>slide-2</c>, ….</param>
/// <param name="DisplayName">The file name shown on the pages.</param>
/// <param name="FilePath">The full path of the slide file.</param>
/// <param name="Source">Where the file came from.</param>
/// <param name="Length">The size of the file in bytes.</param>
/// <param name="Format">The format OpenSlide detects, such as <c>aperio</c>.</param>
public sealed record OpenedSlide(string Name, string DisplayName, string FilePath, SlideSource Source, long Length, string? Format);

/// <summary>
/// The slides opened while the app runs, and the <see cref="ISlideResolver"/> for them: what the open dialog adds to
/// and the Deep Zoom and OME-Zarr endpoints serve. The pages list it, so a slide can be switched to without a
/// restart.
/// </summary>
/// <remarks>
/// <para>
/// Each slide is named <c>slide-1</c>, <c>slide-2</c>, … in the order it is opened; names are never reused, so a
/// bookmarked URL does not come to mean another slide. A file opened again under the same full path returns its
/// first entry rather than a second one.
/// </para>
/// <para>
/// Uploaded files are copied to a directory under the temporary directory, which is removed when the app stops
/// (for a configured <c>Web:UploadDirectory</c>, only its files are removed). When the library is full, the slide
/// opened least recently, and with it the uploaded copy, is dropped. All members are thread-safe.
/// </para>
/// </remarks>
public sealed class SlideLibrary : ISlideResolver, IDisposable
{
    /// <summary>The default of <c>Web:MaxOpenSlides</c>.</summary>
    public const int DefaultMaxSlides = 20;

    // Names longer than this would hit the path length limit of Windows on top of the temporary directory.
    private const int MaxUploadNameLength = 120;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly TimeSpan AbandonedUploadAge = TimeSpan.FromDays(1);

    private readonly SlideCache _cache;
    private readonly ILogger<SlideLibrary> _logger;
    private readonly List<OpenedSlide> _slides = []; // most recently opened first
    private readonly Lock _lock = new();
    private readonly string _uploadDirectory;
    private readonly bool _ownsUploadDirectory;
    private int _next;
    private bool _disposed;

    /// <summary>Creates an empty library.</summary>
    /// <param name="cache">The cache the slides are opened through, shared with the endpoints.</param>
    /// <param name="configuration">Reads <c>Web:MaxOpenSlides</c> and <c>Web:UploadDirectory</c>.</param>
    /// <param name="logger">Receives a warning for each uploaded copy that cannot be deleted.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">An option is not valid.</exception>
    public SlideLibrary(SlideCache cache, IConfiguration configuration, ILogger<SlideLibrary> logger)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logger);

        _cache = cache;
        _logger = logger;
        MaxSlides = configuration.GetValue("Web:MaxOpenSlides", DefaultMaxSlides);
        if (MaxSlides < 1)
        {
            throw new InvalidOperationException($"Web:MaxOpenSlides must be at least 1, not {MaxSlides}.");
        }

        string? configured = configuration["Web:UploadDirectory"];
        if (string.IsNullOrEmpty(configured))
        {
            string parent = Path.Combine(Path.GetTempPath(), "OpenSlideSharp.Web");
            DeleteAbandonedUploads(parent);
            _uploadDirectory = Path.Combine(
                parent,
                "run-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6]);
            _ownsUploadDirectory = true;
        }
        else
        {
            try
            {
                _uploadDirectory = Path.GetFullPath(configured);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidOperationException($"Web:UploadDirectory '{configured}' is not a valid path.", e);
            }
        }
    }

    /// <summary>Gets how many slides the library keeps, the value of <c>Web:MaxOpenSlides</c>.</summary>
    public int MaxSlides { get; }

    /// <summary>Gets the directory uploaded files are copied to.</summary>
    public string UploadDirectory => _uploadDirectory;

    /// <summary>Gets the slides, most recently opened first.</summary>
    public IReadOnlyList<OpenedSlide> Slides
    {
        get
        {
            lock (_lock)
            {
                return [.. _slides];
            }
        }
    }

    /// <summary>
    /// Adds a slide, after checking that OpenSlide recognizes and can open it, and drops the oldest slides over
    /// <see cref="MaxSlides"/>.
    /// </summary>
    /// <param name="filePath">Path of the slide file.</param>
    /// <param name="source">Where the file came from; an uploaded one is deleted when the library drops it.</param>
    /// <param name="displayName">The name to show, by default the file name.</param>
    /// <returns>The new entry, or the existing one when the same path is already in the library.</returns>
    /// <exception cref="ArgumentException"><paramref name="filePath"/> is empty or not a valid path.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidOperationException">OpenSlide does not recognize the format, cannot open the file, or the library has been disposed.</exception>
    public OpenedSlide Open(string filePath, SlideSource source, string? displayName = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"'{fullPath}' does not exist.", fullPath);
        }

        lock (_lock)
        {
            if (FindByNameOrPath(fullPath) is { } known)
            {
                return known;
            }
        }

        string? format = OpenSlide.DetectFormat(fullPath)
            ?? throw new InvalidOperationException($"OpenSlide does not recognize the format of '{fullPath}'.");

        // Opening it now tells the dialog at once when OpenSlide cannot read the file, instead of a 404 later on.
        using (SlideLease? lease = _cache.TryAcquire(fullPath))
        {
            if (lease is null)
            {
                throw new InvalidOperationException($"OpenSlide cannot open '{fullPath}'.");
            }
        }

        List<OpenedSlide>? dropped = null;
        OpenedSlide slide;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (FindByNameOrPath(fullPath) is { } known)
            {
                return known; // another request opened it while this one checked it
            }

            slide = new OpenedSlide(
                "slide-" + (++_next).ToString(CultureInfo.InvariantCulture),
                string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(fullPath) : displayName,
                fullPath,
                source,
                new FileInfo(fullPath).Length,
                format);

            _slides.Insert(0, slide);
            while (_slides.Count > MaxSlides)
            {
                (dropped ??= []).Add(_slides[^1]);
                _slides.RemoveAt(_slides.Count - 1);
            }
        }

        if (dropped is not null)
        {
            foreach (OpenedSlide old in dropped)
            {
                Forget(old);
            }
        }

        return slide;
    }

    /// <summary>Gets the slide with a <c>{slide}</c> name, if it is in the library.</summary>
    /// <param name="name">The name from the URL.</param>
    /// <param name="slide">The slide, if found.</param>
    public bool TryGet(string name, [NotNullWhen(true)] out OpenedSlide? slide)
    {
        lock (_lock)
        {
            slide = FindByNameOrPath(name);
        }

        return slide is not null;
    }

    /// <summary>Removes a slide and deletes its uploaded copy, if it has one.</summary>
    /// <param name="name">The name from the URL.</param>
    /// <returns><see langword="true"/> if it was in the library.</returns>
    public bool Remove(string name)
    {
        OpenedSlide? slide;
        lock (_lock)
        {
            int index = _slides.FindIndex(s => string.Equals(s.Name, name, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            slide = _slides[index];
            _slides.RemoveAt(index);
        }

        Forget(slide);
        return true;
    }

    /// <summary>Returns a path in the upload directory for a file about to be written there.</summary>
    /// <param name="fileName">The name the browser sent; the directory part and invalid characters are dropped.</param>
    /// <exception cref="ArgumentException"><paramref name="fileName"/> is empty.</exception>
    public string CreateUploadPath(string fileName)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        Directory.CreateDirectory(_uploadDirectory);

        var name = new StringBuilder(Path.GetFileName(fileName).Length);
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char c in Path.GetFileName(fileName))
        {
            name.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        // Windows drops trailing dots and spaces from a name, so the file written would not be the one named.
        string safe = name.ToString().Trim().TrimEnd('.', ' ');
        if (safe.Length > MaxUploadNameLength)
        {
            safe = safe[..MaxUploadNameLength].TrimEnd('.', ' ');
        }

        if (safe.Length == 0)
        {
            safe = "slide";
        }

        return Path.Combine(_uploadDirectory, Guid.NewGuid().ToString("N")[..8] + "-" + safe);
    }

    /// <inheritdoc/>
    public bool TryResolve(string urlPath, [NotNullWhen(true)] out string? filePath)
    {
        if (TryGet(urlPath, out OpenedSlide? slide))
        {
            filePath = slide.FilePath;
            return true;
        }

        filePath = null;
        return false;
    }

    /// <summary>Removes the uploaded copies of this run, and of earlier runs that stopped without cleaning up.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _slides.Clear();
        }

        // The slides themselves are closed by the SlideCache, which the host disposes in its own time.
        if (!Directory.Exists(_uploadDirectory))
        {
            return;
        }

        try
        {
            if (_ownsUploadDirectory)
            {
                Directory.Delete(_uploadDirectory, recursive: true);
            }
            else
            {
                foreach (string file in Directory.EnumerateFiles(_uploadDirectory))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not delete the uploaded slides in {Directory}.", _uploadDirectory);
        }
    }

    // The entry for a full path, or null. The caller holds the lock.
    private OpenedSlide? FindByNameOrPath(string nameOrPath)
    {
        foreach (OpenedSlide slide in _slides)
        {
            if (string.Equals(slide.Name, nameOrPath, StringComparison.Ordinal)
                || string.Equals(slide.FilePath, nameOrPath, PathComparison))
            {
                return slide;
            }
        }

        return null;
    }

    // Closes a slide and deletes its uploaded copy.
    private void Forget(OpenedSlide slide)
    {
        // Close it first: on Windows the file cannot be deleted while OpenSlide still has it open.
        _cache.Evict(slide.FilePath);
        if (slide.Source != SlideSource.Upload)
        {
            return;
        }

        try
        {
            File.Delete(slide.FilePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not delete the uploaded copy {Path}.", slide.FilePath);
        }
    }

    private void DeleteAbandonedUploads(string parent)
    {
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(parent, "run-*"))
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) > AbandonedUploadAge)
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(e, "Could not clean up abandoned uploads in {Directory}.", parent);
        }
    }
}
