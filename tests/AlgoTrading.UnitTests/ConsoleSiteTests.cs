using System.Net;
using AlgoTrading.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.UnitTests;

/// <summary>
/// What a search engine sees at an address the console does not own (Search Console, 19 Oct 2026): every unknown path
/// answered the landing page with a 200 ("soft 404"), and a missing docs page answered 401.
/// </summary>
public sealed class ConsoleSiteTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "console-site-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs", "architecture"));
        await File.WriteAllTextAsync(Path.Combine(_root, "index.html"), "<!doctype html><title>console</title>");
        await File.WriteAllTextAsync(Path.Combine(_root, "home.html"), "<!doctype html><title>home</title>");
        await File.WriteAllTextAsync(Path.Combine(_root, "ira.html"), "<!doctype html><title>Ira</title>");
        await File.WriteAllTextAsync(Path.Combine(_root, "docs", "index.html"), "<!doctype html><title>docs</title>");
        await File.WriteAllTextAsync(Path.Combine(_root, "docs", "architecture", "index.html"), "<!doctype html><title>architecture</title>");
        Directory.CreateDirectory(Path.Combine(_root, "report2", "spark"));
        await File.WriteAllTextAsync(Path.Combine(_root, "report2", "spark", "index.html"), "<!doctype html><title>report</title>");
        Directory.CreateDirectory(Path.Combine(_root, "assets"));
        await File.WriteAllTextAsync(Path.Combine(_root, "assets", "main-DWeLwAQk.js"), "console.log(1);");
        await File.WriteAllTextAsync(Path.Combine(_root, "theme-boot.js"), "console.log(2);");
        await File.WriteAllTextAsync(Path.Combine(_root, "favicon.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        await File.WriteAllTextAsync(Path.Combine(_root, "ira-sw.js"), "self.addEventListener('fetch', () => {});");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test", ContentRootPath = _root, WebRootPath = _root });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.UseFolderRedirects();
        _app.UseConsoleDefaultFiles();
        _app.UseConsoleStaticFiles();
        _app.UseRouting();
        _app.MapConsoleFallbacks();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task The_root_is_the_static_homepage_and_the_docs_keep_their_index()
    {
        using var root = await _client.GetAsync("/");
        using var docs = await _client.GetAsync("/docs/");

        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Equal("<!doctype html><title>home</title>", await root.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, docs.StatusCode);
        Assert.Equal("<!doctype html><title>docs</title>", await docs.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_build_without_the_homepage_still_answers_the_root_with_the_app()
    {
        File.Delete(Path.Combine(_root, "home.html"));

        using var root = await _client.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Equal("<!doctype html><title>console</title>", await root.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/desk")]
    [InlineData("/portfolio")]
    [InlineData("/funds")]
    [InlineData("/funds/calculators")]
    [InlineData("/funds/explore")]
    [InlineData("/funds/tools")]
    [InlineData("/funds/types")]
    [InlineData("/ai/assistant")]
    [InlineData("/today")]
    [InlineData("/admin/users")]
    public async Task Every_console_route_is_the_app_with_a_200(string path)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("<!doctype html><title>console</title>", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Every_top_level_route_the_app_serves_is_a_console_route_and_never_indexed()
    {
        // A workspace added to App.tsx but not here loads, yet answers a 404 that tells a browser and a crawler the
        // page does not exist (the Mutual funds workspace at /funds, 7 Dec 2026).
        string app = File.ReadAllText(Path.Combine(RepoRoot(), "web", "src", "App.tsx"));
        string program = File.ReadAllText(Path.Combine(RepoRoot(), "src", "AlgoTrading.Api", "Program.cs"));
        var segments = System.Text.RegularExpressions.Regex.Matches(app, "path=\"/([a-z0-9-]+)")
            .Select(m => m.Groups[1].Value)
            .Where(s => s != "ira") // the phone app's own shell
            .Distinct()
            .ToList();

        Assert.Contains("funds", segments);
        Assert.Empty(segments.Where(s => !ConsoleSite.Routes.Contains(s)));
        Assert.Empty(segments.Where(s => !program.Contains($"\"/{s}\"", StringComparison.Ordinal)));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AlgoTrading.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found.");
    }

    [Theory]
    [InlineData("/this-page-does-not-exist")]
    [InlineData("/broker")]
    [InlineData("/desktop")]
    [InlineData("/old/strategies/page")]
    public async Task An_address_the_console_does_not_own_is_a_404_the_app_can_still_render_and_not_indexed(string path)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("noindex, nofollow", string.Join(',', response.Headers.GetValues("X-Robots-Tag")));
        Assert.Equal("<!doctype html><title>console</title>", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_missing_docs_page_is_a_404_page_not_a_401_and_real_docs_pages_still_load()
    {
        using var missing = await _client.GetAsync("/docs/no-such-page/");
        using var real = await _client.GetAsync("/docs/architecture/");

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("Page not found", await missing.Content.ReadAsStringAsync());
        Assert.Equal("noindex, nofollow", string.Join(',', missing.Headers.GetValues("X-Robots-Tag")));
        Assert.Equal(HttpStatusCode.OK, real.StatusCode);
        Assert.Equal("<!doctype html><title>architecture</title>", await real.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Health_is_a_real_200_for_the_desk_pager_and_sentinel()
    {
        using var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_api_and_ira_keep_their_own_answers()
    {
        using var api = await _client.GetAsync("/api/nothing");
        using var ira = await _client.GetAsync("/ira/settings");

        Assert.Equal(HttpStatusCode.NotFound, api.StatusCode);
        Assert.Empty(await api.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, ira.StatusCode);
        Assert.Equal("<!doctype html><title>Ira</title>", await ira.Content.ReadAsStringAsync());
    }
    [Theory]
    [InlineData("/report2/spark", "/report2/spark/")]
    [InlineData("/docs", "/docs/")]
    [InlineData("/docs/architecture", "/docs/architecture/")]
    [InlineData("/report2/spark?v=2", "/report2/spark/?v=2")]
    public async Task A_folder_page_asked_without_its_slash_moves_to_its_folder_form(string asked, string location)
    {
        var response = await _client.GetAsync(asked);

        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal(location, response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task A_folder_page_opens_at_its_folder_form()
    {
        var response = await _client.GetAsync("/report2/spark/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<title>report</title>", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/report2")]          // a folder with no index.html of its own
    [InlineData("/admin")]            // a console route, not a folder
    [InlineData("/report2/missing")]
    [InlineData("/index.html")]
    [InlineData("/")]
    public void Only_a_folder_with_an_index_page_is_redirected(string path)
    {
        var files = _app.Services.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider;

        Assert.Null(ConsoleSite.FolderRedirect(path, files));
    }

    [Fact]
    public async Task A_hashed_build_file_is_cached_for_a_year_and_a_page_is_checked_on_every_load()
    {
        var hashed = await _client.GetAsync("/assets/main-DWeLwAQk.js");
        var theme = await _client.GetAsync("/theme-boot.js");
        var icon = await _client.GetAsync("/favicon.svg?v=sprout");
        var worker = await _client.GetAsync("/ira-sw.js");
        var page = await _client.GetAsync("/funds");
        var home = await _client.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, hashed.StatusCode);
        Assert.Equal(ConsoleSite.ImmutableCache, hashed.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.OK, theme.StatusCode);
        Assert.Equal(ConsoleSite.StableCache, theme.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
        Assert.Equal(ConsoleSite.StableCache, icon.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.OK, worker.StatusCode);
        Assert.Null(worker.Headers.CacheControl);
        Assert.Equal("no-cache", page.Headers.CacheControl?.ToString());
        Assert.Equal("no-cache", home.Headers.CacheControl?.ToString());
        Assert.Contains("<title>home</title>", await home.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/assets/main-DWeLwAQk.js", true)]
    [InlineData("/assets/index-Bx_9-a1Z.css", true)]
    [InlineData("/assets/inter-latin-400-normal-C38fXH4l.woff2", true)]
    [InlineData("/theme-boot.js", false)]
    [InlineData("/assets/logo.png", false)]            // no hash in the name
    [InlineData("/assets/sub/main-DWeLwAQk.js", false)]
    [InlineData("/docs/assets/main-DWeLwAQk.js", false)]
    public void Only_a_build_file_named_by_its_hash_is_immutable(string path, bool immutable) =>
        Assert.Equal(immutable, ConsoleSite.IsHashedAsset(path));

    [Theory]
    [InlineData("/theme-boot.js", true)]
    [InlineData("/fonts/geist-latin.woff2", true)]
    [InlineData("/screens/option-chain-dark.webp", true)]
    [InlineData("/brand/og-image.png", true)]
    [InlineData("/favicon.svg", true)]
    [InlineData("/ira-sw.js", false)]                 // a service worker must update at once
    [InlineData("/manifest.webmanifest", false)]
    [InlineData("/docs/theme-boot.js", false)]        // only the root's own copy
    public void Fonts_pictures_and_the_theme_script_are_kept_a_day(string path, bool stable) =>
        Assert.Equal(stable, ConsoleSite.IsStableFile(path));
}
