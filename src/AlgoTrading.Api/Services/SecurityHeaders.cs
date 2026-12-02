namespace AlgoTrading.Api.Services;

/// <summary>
/// The content-security policy for a request path.
/// </summary>
/// <remarks>
/// <para>
/// The console and the API share one origin, so one policy covers both. It is built for what the SPA actually loads:
/// its own bundles, fonts and images, inline styles (React and Excalidraw set style attributes), blob workers
/// (Excalidraw), same-origin fetch and websockets (SignalR). Nothing on the console is loaded from a third party, so
/// nothing else is allowed there: a script injected through any future XSS cannot run, and no other site may frame
/// the console.
/// </para>
/// <para>
/// The public pages are the one exception. Cloudflare Web Analytics injects its beacon into the HTML it proxies, and
/// until 3 Dec 2026 this policy refused it on every page, so the dashboard counted no visitors at all while bots and
/// the desk's own probes filled the request logs. The homepage, the documentation and the published reports
/// (<see cref="PublicPagePrefixes"/>) now allow that one script and its one endpoint. They are static pages with no
/// sign-in and no data of anyone's. The console, the API, the Ira shell and the private reports under /r/ keep the
/// strict policy.
/// </para>
/// </remarks>
public static class SecurityHeaders
{
    /// <summary>Cloudflare Web Analytics' beacon script.</summary>
    public const string AnalyticsScriptOrigin = "https://static.cloudflareinsights.com";

    /// <summary>Where the beacon reports.</summary>
    public const string AnalyticsReportOrigin = "https://cloudflareinsights.com";

    /// <summary>Static, signed-out pages under these folders (wwwroot), besides the homepage itself.</summary>
    public static readonly string[] PublicPagePrefixes = ["/docs/", "/testing/", "/total-analysis/", "/trendrider/"];

    /// <summary>
    /// True for the homepage and the static public pages. Only the trailing-slash forms count: /docs redirects to
    /// /docs/ before any page is served, and a path that merely starts with the same letters (/docsx) is not one.
    /// </summary>
    public static bool IsPublicPage(string? path)
    {
        if (string.IsNullOrEmpty(path) || path == "/" || path.Equals("/home.html", StringComparison.Ordinal))
            return true;
        foreach (var prefix in PublicPagePrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>The Content-Security-Policy header for a request path.</summary>
    public static string ContentSecurityPolicy(string? path)
    {
        var analytics = IsPublicPage(path);
        return
            "default-src 'self'; " +
            "script-src 'self'" + (analytics ? " " + AnalyticsScriptOrigin : "") + "; " +
            "style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data: blob:; " +
            // Excalidraw registers a CDN (esm.sh) fallback for every font family
            // it knows; the families the board uses ship in wwwroot/excalidraw,
            // so the fallback is refused here on purpose — the whiteboard's
            // console shows the refusals, and the 12 MB Chinese handwriting
            // family it would otherwise fetch never leaves the CDN.
            "font-src 'self' data:; " +
            "connect-src 'self' ws: wss:" + (analytics ? " " + AnalyticsReportOrigin : "") + "; " +
            "worker-src 'self' blob:; " +
            // A spoken reply plays from a blob: URL of the MP3 the API returned (AI → Assistant).
            "media-src 'self' blob:; " +
            "manifest-src 'self'; " +
            "object-src 'none'; " +
            "base-uri 'self'; " +
            "form-action 'self'; " +
            "frame-ancestors 'none'";
    }
}
