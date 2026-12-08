using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace OpenSlideSharp.Web.Tests;

public sealed class WebSampleTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static WebApplicationFactory<Program> CreateFactory(string slidePath) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseSetting("SlidePath", slidePath));

    private static WebApplicationFactory<Program> CreateFactory() => new();

    [Fact]
    public async Task SingleMode_IndexShowsViewer()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory(Fixture("boxes.tiff"));
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/", TestContext.Current.CancellationToken);
        string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/dz/slide.dzi", html);
        Assert.Contains("openseadragon", html);
        Assert.Contains("boxes.tiff - Slide Viewer", html);
    }

    [Fact]
    public async Task DirectoryMode_ListsSlides()
    {
        string root = Path.Combine(Path.GetTempPath(), "openslidesharp-web-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a"));
        try
        {
            File.Copy(Fixture("boxes.tiff"), Path.Combine(root, "a", "boxes.tiff"));
            File.WriteAllText(Path.Combine(root, "notes.txt"), "not a slide");

            await using WebApplicationFactory<Program> factory = CreateFactory(root);
            using HttpClient client = factory.CreateClient();

            using HttpResponseMessage response = await client.GetAsync("/", TestContext.Current.CancellationToken);
            string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("a/boxes.tiff", html);
            Assert.DoesNotContain("notes.txt", html);

            // The slide page of a listed slide works in directory mode too.
            using HttpResponseMessage slide = await client.GetAsync("/slide/a/boxes.tiff", TestContext.Current.CancellationToken);
            string slideHtml = await slide.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, slide.StatusCode);
            Assert.Contains("/dz/a/boxes.tiff.dzi", slideHtml);

            using HttpResponseMessage missing = await client.GetAsync("/slide/notes.txt", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SlidePage_ShowsPropertiesAssociatedAndOmeZarr()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory(Fixture("small.svs"));
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/", TestContext.Current.CancellationToken);
        string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("openslide.vendor", html);
        Assert.Contains("thumbnail", html);
        Assert.Contains("/zarr/slide.zarr/", html);
        Assert.Contains("vizarr", html);
    }

    [Fact]
    public async Task StaticAssets_Served()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory(Fixture("boxes.tiff"));
        using HttpClient client = factory.CreateClient();

        foreach (string path in new[] { "/lib/openseadragon.min.js", "/lib/openseadragon-scalebar.js", "/lib/images/home_rest.png", "/viewer/viewer.js", "/viewer/viewer.css" })
        {
            using HttpResponseMessage response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} returned {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task Endpoints_ServeDeepZoomAndOmeZarr()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory(Fixture("boxes.tiff"));
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage dzi = await client.GetAsync("/dz/slide.dzi", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, dzi.StatusCode);
        using HttpResponseMessage zarr = await client.GetAsync("/zarr/slide.zarr/zarr.json", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, zarr.StatusCode);
    }

    [Fact]
    public async Task WithoutSlidePath_IndexOffersToOpenASlide()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/", TestContext.Current.CancellationToken);
        string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("id=\"open-dialog\"", html, StringComparison.Ordinal);
        Assert.Contains("data-open-on-load=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains("This session", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_AddsTheSlideToTheSession_AndServesIt()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory();
        using HttpClient client = factory.CreateClient();
        CancellationToken ct = TestContext.Current.CancellationToken;

        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/open", new { path = Fixture("boxes.tiff") }, ct);
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        JsonElement slide = document.RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("boxes.tiff", slide.GetProperty("displayName").GetString());
        string name = slide.GetProperty("name").GetString()!;
        Assert.Equal("/slide/" + name, slide.GetProperty("url").GetString());

        using HttpResponseMessage page = await client.GetAsync("/slide/" + name, ct);
        string html = await page.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains($"/dz/{name}.dzi", html, StringComparison.Ordinal);

        using HttpResponseMessage dzi = await client.GetAsync($"/dz/{name}.dzi", ct);
        Assert.Equal(HttpStatusCode.OK, dzi.StatusCode);

        using HttpResponseMessage index = await client.GetAsync("/", ct);
        Assert.Contains("boxes.tiff", await index.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_RejectsAFileThatIsNotASlide()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory();
        using HttpClient client = factory.CreateClient();
        CancellationToken ct = TestContext.Current.CancellationToken;

        string text = Path.Combine(Path.GetTempPath(), "openslidesharp-not-a-slide-" + Guid.NewGuid().ToString("N") + ".tif");
        File.WriteAllText(text, "not a slide");
        try
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync("/api/open", new { path = text }, ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("does not recognize", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            using HttpResponseMessage missing = await client.PostAsJsonAsync("/api/open", new { path = text + "-missing" }, ct);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        }
        finally
        {
            File.Delete(text);
        }
    }

    [Fact]
    public async Task SlidePage_ListsTheOtherSlidesOfTheSession()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory();
        using HttpClient client = factory.CreateClient();
        CancellationToken ct = TestContext.Current.CancellationToken;

        string first = await OpenAsync(client, Fixture("boxes.tiff"), ct);
        string second = await OpenAsync(client, Fixture("small.svs"), ct);

        using HttpResponseMessage response = await client.GetAsync("/slide/" + first, ct);
        string html = await response.Content.ReadAsStringAsync(ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Other slides", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"/slide/{second}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"href=\"/slide/{first}\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_CopiesTheSlide_AndRemoveDeletesTheCopy()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory();
        using HttpClient client = factory.CreateClient();
        CancellationToken ct = TestContext.Current.CancellationToken;

        using var form = new MultipartFormDataContent();
        using var file = new StreamContent(File.OpenRead(Fixture("small.svs")));
        form.Add(file, "file", "small.svs");

        using HttpResponseMessage response = await client.PostAsync("/api/upload", form, ct);
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        JsonElement slide = document.RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("small.svs", slide.GetProperty("displayName").GetString());
        string name = slide.GetProperty("name").GetString()!;

        using HttpResponseMessage page = await client.GetAsync("/slide/" + name, ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        string directory = factory.Services.GetRequiredService<SlideLibrary>().UploadDirectory;
        Assert.Single(Directory.GetFiles(directory));

        using HttpResponseMessage removed = await client.DeleteAsync("/api/slides/" + name, ct);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Empty(Directory.GetFiles(directory));

        using HttpResponseMessage gone = await client.GetAsync("/slide/" + name, ct);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Upload_RejectsABodyWithoutAFile()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory();
        using HttpClient client = factory.CreateClient();
        CancellationToken ct = TestContext.Current.CancellationToken;

        using var form = new MultipartFormDataContent { { new StringContent("1"), "notAFile" } };
        using HttpResponseMessage response = await client.PostAsync("/api/upload", form, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Browse_ListsDirectoriesAndSlides()
    {
        string root = Path.Combine(Path.GetTempPath(), "openslidesharp-browse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a"));
        try
        {
            File.Copy(Fixture("boxes.tiff"), Path.Combine(root, "a", "boxes.tiff"));
            File.WriteAllText(Path.Combine(root, "notes.txt"), "not a slide");

            await using WebApplicationFactory<Program> factory = CreateFactory();
            using HttpClient client = factory.CreateClient();
            CancellationToken ct = TestContext.Current.CancellationToken;

            using HttpResponseMessage response = await client.GetAsync("/api/browse?path=" + Uri.EscapeDataString(root), ct);
            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            JsonElement listing = document.RootElement;

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(root, listing.GetProperty("path").GetString());
            Assert.Equal(Directory.GetParent(root)!.FullName, listing.GetProperty("parent").GetString());
            Assert.Equal(
                "a",
                Assert.Single(listing.GetProperty("directories").EnumerateArray().ToArray()).GetProperty("name").GetString());
            Assert.Empty(listing.GetProperty("slides").EnumerateArray());
            Assert.NotEmpty(listing.GetProperty("roots").EnumerateArray());

            using HttpResponseMessage sub = await client.GetAsync("/api/browse?path=" + Uri.EscapeDataString(Path.Combine(root, "a")), ct);
            using JsonDocument subDocument = JsonDocument.Parse(await sub.Content.ReadAsStringAsync(ct));
            JsonElement slide = Assert.Single(subDocument.RootElement.GetProperty("slides").EnumerateArray().ToArray());

            Assert.Equal(HttpStatusCode.OK, sub.StatusCode);
            Assert.Equal("boxes.tiff", slide.GetProperty("name").GetString());
            Assert.Equal("generic-tiff", slide.GetProperty("format").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> OpenAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/open", new { path }, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return document.RootElement.GetProperty("name").GetString()!;
    }

    [Fact]
    public void CommandLine_MapsPythonOptions()
    {
        IConfiguration configuration = Program.BuildConfiguration(
            ["-s", "510", "-e", "2", "-f", "png", "-Q", "90", "--color-mode", "ignore", "-B", "x.svs"]);

        Assert.Equal("510", configuration["OpenSlide:DeepZoom:TileSize"]);
        Assert.Equal("2", configuration["OpenSlide:DeepZoom:Overlap"]);
        Assert.Equal("png", configuration["OpenSlide:DeepZoom:Format"]);
        Assert.Equal("90", configuration["OpenSlide:DeepZoom:Quality"]);
        Assert.Equal("ignore", configuration["OpenSlide:ColorMode"]);
        Assert.Equal("false", configuration["OpenSlide:DeepZoom:LimitBounds"]);
        Assert.Equal("false", configuration["OpenSlide:OmeZarr:LimitBounds"]);
        Assert.Equal("x.svs", configuration["SlidePath"]);
    }

    [Fact]
    public void CommandLine_ListenAndPortFormUrls()
    {
        IConfiguration configuration = Program.BuildConfiguration(["--listen", "0.0.0.0", "-p", "8080", "slides"]);

        Assert.Equal("http://0.0.0.0:8080", configuration["urls"]);
        Assert.Equal("slides", configuration["SlidePath"]);
        Assert.Null(configuration["OpenSlide:DeepZoom:LimitBounds"]);

        Assert.Equal("http://127.0.0.1:9000", Program.BuildConfiguration(["-p", "9000"])["urls"]);
        Assert.Null(Program.BuildConfiguration([])["urls"]);
    }

    [Fact]
    public void AppSettings_LeaveTheUrlsToTheEnvironment()
    {
        // A "Urls" in appsettings.json would override ASPNETCORE_URLS and ASPNETCORE_HTTP_PORTS. (The sample's own
        // default, http://127.0.0.1:5000, applies only when nothing sets one: see DefaultUrls.)
        IConfiguration settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();

        Assert.Equal("10", settings["OpenSlide:SlideCacheSize"]);
        Assert.Null(settings["Urls"]);
    }

    [Theory]
    [InlineData(null, null, "http://127.0.0.1:5000")]
    [InlineData("urls", "http://0.0.0.0:8080", null)]          // ASPNETCORE_URLS, --urls, -l/-p
    [InlineData("http_ports", "8080", null)]                    // ASPNETCORE_HTTP_PORTS
    [InlineData("https_ports", "8443", null)]                   // ASPNETCORE_HTTPS_PORTS
    [InlineData("Kestrel:Endpoints:Http:Url", "http://*:80", null)]
    public void DefaultUrls_OnlyWhenNothingElseSetsThem(string? key, string? value, string? expected)
    {
        var settings = new Dictionary<string, string?>();
        if (key is not null)
        {
            settings[key] = value;
        }

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        Assert.Equal(expected, Program.DefaultUrls(configuration));
    }

    [Fact]
    public void Run_InvalidOptions_PrintMessageAndUsage_Return2()
    {
        var stderr = new StringWriter();

        int code = Program.Run(["--OpenSlide:SlideCacheSize=0", "-s", "0", Fixture("boxes.tiff")], stderr);

        Assert.Equal(2, code);
        Assert.Contains("SlideCacheSize must be at least 1", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("DeepZoom.TileSize must be at least 1", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Usage: OpenSlideSharp.Web", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Run_InvalidLibraryOptions_PrintMessageAndUsage_Return2()
    {
        var stderr = new StringWriter();

        int code = Program.Run(["--Web:MaxOpenSlides=0", Fixture("boxes.tiff")], stderr);

        Assert.Equal(2, code);
        Assert.Contains("Web:MaxOpenSlides must be at least 1", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Usage: OpenSlideSharp.Web", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Run_BadArguments_Return2()
    {
        var unknown = new StringWriter();
        Assert.Equal(2, Program.Run(["--no-such-option", "x"], unknown));
        Assert.Contains("Unknown option '--no-such-option'", unknown.ToString(), StringComparison.Ordinal);
        Assert.Contains("Usage: OpenSlideSharp.Web", unknown.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CommandLine_RejectsBadArguments()
    {
        Assert.Throws<ArgumentException>(() => Program.BuildConfiguration(["-s"]));
        Assert.Throws<ArgumentException>(() => Program.BuildConfiguration(["--no-such-option", "x"]));
        Assert.Throws<ArgumentException>(() => Program.BuildConfiguration(["a.svs", "b.svs"]));
    }
}
