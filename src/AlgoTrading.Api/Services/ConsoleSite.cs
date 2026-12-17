using System.Text.RegularExpressions;
using Microsoft.Extensions.FileProviders;

namespace AlgoTrading.Api.Services;

/// <summary>
/// The console's pages from wwwroot: the React app's index.html for any route it owns, and the Ira phone app's own
/// shell (ira.html) for /ira.
/// </summary>
/// <remarks>
/// <para>
/// Real files (bundles, icons, <c>ira.webmanifest</c>, <c>ira-sw.js</c>) are served before any of this by the static
/// file middleware, with their own types (.webmanifest is <c>application/manifest+json</c>). The fallbacks below only
/// answer what no file matched.
/// </para>
/// <para>
/// API and hub paths are excluded on purpose: an unknown /api route must answer 404, never a cacheable HTML document
/// that a client then mistakes for JSON. So are a missing web manifest and the service worker's script: a browser that
/// asks for them must get a 404, not the console's HTML read as a manifest or a script. The documentation site under
/// /docs is static HTML of its own.
/// </para>
/// <para>
/// /ira gets ira.html: index.html with the phone app's manifest, icon and name in its head (web/vite.config.ts writes
/// it), so Android installs "Ira" and an iPhone's Add to Home Screen names it "Ira" without waiting for any script. A
/// wwwroot built before it existed falls back to index.html, where the page still works.
/// </para>
/// </remarks>
public static class ConsoleSite
{
    /// <summary>
    /// The console's own top-level routes (web/src/App.tsx), and the old /admin and /trader that redirect inside it.
    /// Only these get the console's index.html with a 200; /ira has its own shell.
    /// </summary>
    public static readonly string[] Routes =
        ["account", "admin", "ai", "data", "desk", "forbidden", "funds", "invite", "login", "markets", "notebook",
         "portfolio", "research", "system", "today", "trade", "trader"];

    private static readonly string RouteAlternatives = string.Join('|', Routes);

    /// <summary>A console route and anything under it: the React app's index.html.</summary>
    public static readonly string FallbackPattern = $"{{*path:regex(^({RouteAlternatives})(/.*)?$)}}";

    /// <summary>
    /// Any other address outside the API, the hubs, Swagger, the docs, /ira and a missing manifest or worker: the
    /// app's index.html (its own "not found" page) with a 404 and noindex. Until 19 Oct 2026 every such address
    /// answered the landing page with a 200, which Google counted as duplicates of / ("soft 404").
    /// </summary>
    public static readonly string NotFoundPattern =
        $@"{{*path:regex(^(?!api(/|$)|hubs(/|$)|swagger(/|$)|docs(/|$)|ira(/|$)|[^/]*\.webmanifest$|ira-sw\.js$|({RouteAlternatives})(/|$)).+$)}}";

    /// <summary>
    /// A missing page under /docs: a 404 page of its own. Before 19 Oct 2026 it fell through to the API's sign-in
    /// policy and answered 401, which Google reports as "blocked due to unauthorized request".
    /// </summary>
    public const string DocsPattern = "docs/{*path}";

    public const string NoIndex = "noindex, nofollow";

    /// <summary>/ira and anything under it: the phone app's shell.</summary>
    public const string IraPattern = "ira/{*path}";

    public const string IraShell = "ira.html";

    /// <summary>The public homepage: plain HTML, built from web/home.html, that "/" serves before any app loads.</summary>
    public const string HomePage = "home.html";

    /// <summary>
    /// The folder form of an address asked without its trailing slash, when wwwroot has that folder with an index.html:
    /// "/report2/spark" → "/report2/spark/". Otherwise null. A page in a folder (the docs, a published report) has
    /// one address, and the short form people type or share opens it instead of the app's 404. Until 5 Dec 2026 this
    /// was done for /docs alone.
    /// </summary>
    public static string? FolderRedirect(string path, IFileProvider files)
    {
        if (path.Length < 2 || path[0] != '/' || path.EndsWith('/') || Path.HasExtension(path)) return null;
        return files.GetFileInfo(path[1..] + "/index.html").Exists ? path + "/" : null;
    }

    /// <summary>Sends a folder page's short address to its folder form (<see cref="FolderRedirect"/>) with a 301.</summary>
    public static IApplicationBuilder UseFolderRedirects(this IApplicationBuilder app)
    {
        var files = app.ApplicationServices.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider;
        return app.Use(async (context, next) =>
        {
            if (FolderRedirect(context.Request.Path.Value ?? string.Empty, files) is { } folder)
            {
                context.Response.Redirect(folder + context.Request.QueryString, permanent: true);
                return;
            }
            await next();
        });
    }

    /// <summary>
    /// The default document of a folder: home.html where there is one (only the site's root has it), then index.html
    /// (the docs pages). So "/" is the homepage as static HTML, with no React and no WebGL to wait for (8 Nov 2026,
    /// the sprout redesign), and a wwwroot built before home.html existed still answers "/" with the app, whose own
    /// route for "/" shows the old landing page.
    /// </summary>
    public static IApplicationBuilder UseConsoleDefaultFiles(this IApplicationBuilder app)
    {
        var options = new DefaultFilesOptions();
        options.DefaultFileNames.Clear();
        options.DefaultFileNames.Add(HomePage);
        options.DefaultFileNames.Add("index.html");
        return app.UseDefaultFiles(options);
    }

    /// <summary>The cache header of a build file whose name carries its content hash: it never changes at that address.</summary>
    public const string ImmutableCache = "public, max-age=31536000, immutable";

    private static readonly Regex HashedAsset = new(@"^/assets/[^/]+-[A-Za-z0-9_-]{8}\.[a-z0-9]+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// True for a Vite build file under /assets whose name ends in its content hash ("/assets/main-DWeLwAQk.js"). A new
    /// build gives changed content a new name, so the old address can be kept for a year.
    /// </summary>
    public static bool IsHashedAsset(string path) => HashedAsset.IsMatch(path);

    /// <summary>
    /// The cache header of a file kept under a fixed name: a day fresh, then for a week more the cached copy is used at
    /// once while the browser fetches the new one behind it, so a change still shows within a day.
    /// </summary>
    public const string StableCache = "public, max-age=86400, stale-while-revalidate=604800";

    /// <summary>The one script every page waits on before it paints. It is not built, so its name carries no hash.</summary>
    public const string ThemeBootScript = "/theme-boot.js";

    private static readonly HashSet<string> StableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".woff2", ".woff", ".ttf", ".webp", ".png", ".jpg", ".jpeg", ".gif", ".avif", ".svg", ".ico",
    };

    /// <summary>
    /// True for a font, a picture or the theme script. A service worker and a manifest are left out: a browser must see
    /// a new one of those at once.
    /// </summary>
    public static bool IsStableFile(string path) =>
        path == ThemeBootScript || StableExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// The static files' cache headers. A hashed build file is immutable: without a header of ours Cloudflare gave it its
    /// default four hours, after which every page load asked again for each of the ~30 bundles a page uses, and on
    /// 12 Dec 2026 the owner's connection reached Cloudflare in Paris, ~190 ms a round trip, so each ask cost that much.
    /// An HTML page is no-cache: it names the bundles, so a browser must check it on every load to see a deploy at once.
    /// Fonts, pictures and the theme script had the same four hours; on 17 Dec 2026 the first visit after them waited
    /// about a second on the theme script and the font, as each check went from Paris to the server in India.
    /// </summary>
    public static StaticFileOptions FileOptions() => new()
    {
        OnPrepareResponse = context =>
        {
            string path = context.Context.Request.Path.Value ?? string.Empty;
            if (IsHashedAsset(path))
                context.Context.Response.Headers.CacheControl = ImmutableCache;
            else if (context.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                context.Context.Response.Headers.CacheControl = "no-cache";
            else if (IsStableFile(path))
                context.Context.Response.Headers.CacheControl = StableCache;
        },
    };

    /// <summary>The static files, with <see cref="FileOptions"/>'s cache headers.</summary>
    public static IApplicationBuilder UseConsoleStaticFiles(this IApplicationBuilder app) => app.UseStaticFiles(FileOptions());

    /// <summary>Maps the two fallbacks; both are open to anyone, as a page's HTML is (the data behind it is not).</summary>
    public static void MapConsoleFallbacks(this WebApplication app)
    {
        // The desk, the pager and Sentinel ask GET /health whether the API is up. It had no endpoint of its own and
        // passed only because the fallback answered every unknown path with a 200; with unknown paths now a 404 it
        // must be a real endpoint (19 Oct 2026: the first deploy without it read as "API restart FAILED").
        app.MapGet("/health", () => Results.Text("ok")).AllowAnonymous().ExcludeFromDescription();
        app.MapFallbackToFile(FallbackPattern, "index.html", FileOptions()).AllowAnonymous();
        app.MapFallback(IraPattern, ServeIraShellAsync).AllowAnonymous();
        app.MapFallback(NotFoundPattern, ServeAppNotFoundAsync).AllowAnonymous();
        app.MapFallback(DocsPattern, ServeDocsNotFoundAsync).AllowAnonymous();
    }

    private static async Task ServeAppNotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.Headers["X-Robots-Tag"] = NoIndex;
        var file = context.RequestServices.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider.GetFileInfo("index.html");
        if (!file.Exists) return;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.SendFileAsync(file, context.RequestAborted);
    }

    private static async Task ServeDocsNotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.Headers["X-Robots-Tag"] = NoIndex;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(DocsNotFoundHtml, context.RequestAborted);
    }

    private const string DocsNotFoundHtml =
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"robots\" content=\"noindex\">"
        + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>Page not found · OpenFNO Docs</title>"
        + "<link rel=\"stylesheet\" href=\"/docs/assets/docs.css\"></head><body><main style=\"max-width:40rem;margin:4rem auto;padding:0 1rem\">"
        + "<h1>Page not found</h1><p>There is no docs page at this address.</p><p><a href=\"/docs/\">Go to the documentation</a></p>"
        + "</main></body></html>";

    private static async Task ServeIraShellAsync(HttpContext context)
    {
        var files = context.RequestServices.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider;
        var file = files.GetFileInfo(IraShell);
        if (!file.Exists) file = files.GetFileInfo("index.html");
        if (!file.Exists)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        // The shell names the bundle of the day: a phone must ask again rather than launch yesterday's.
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.SendFileAsync(file, context.RequestAborted);
    }
}
