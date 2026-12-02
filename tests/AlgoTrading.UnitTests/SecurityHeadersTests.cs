using AlgoTrading.Api.Services;
using Xunit;

namespace AlgoTrading.UnitTests;

public class SecurityHeadersTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/home.html")]
    [InlineData("/docs/")]
    [InlineData("/docs/strategies/spark/")]
    [InlineData("/testing/spark/")]
    [InlineData("/total-analysis/")]
    [InlineData("/trendrider/")]
    public void A_public_page_may_load_cloudflare_web_analytics(string path)
    {
        var policy = SecurityHeaders.ContentSecurityPolicy(path);

        Assert.True(SecurityHeaders.IsPublicPage(path));
        Assert.Contains("script-src 'self' https://static.cloudflareinsights.com;", policy);
        Assert.Contains("connect-src 'self' ws: wss: https://cloudflareinsights.com;", policy);
    }

    [Theory]
    [InlineData("/trade/runs")]
    [InlineData("/login")]
    [InlineData("/api/Dhan/session")]
    [InlineData("/hubs/live")]
    [InlineData("/ira")]
    [InlineData("/r/some-report/")]
    [InlineData("/docsx")]
    [InlineData("/assets/main.js")]
    public void The_console_the_api_and_private_reports_stay_strict(string path)
    {
        var policy = SecurityHeaders.ContentSecurityPolicy(path);

        Assert.False(SecurityHeaders.IsPublicPage(path));
        Assert.Contains("script-src 'self';", policy);
        Assert.Contains("connect-src 'self' ws: wss:;", policy);
        Assert.DoesNotContain("cloudflareinsights", policy);
    }

    [Fact]
    public void Everything_else_is_the_same_on_both()
    {
        var strict = SecurityHeaders.ContentSecurityPolicy("/trade");
        var open = SecurityHeaders.ContentSecurityPolicy("/docs/");

        Assert.Equal(
            strict.Replace("script-src 'self';", "").Replace("connect-src 'self' ws: wss:;", ""),
            open.Replace("script-src 'self' https://static.cloudflareinsights.com;", "")
                .Replace("connect-src 'self' ws: wss: https://cloudflareinsights.com;", ""));
        Assert.Contains("frame-ancestors 'none'", open);
        Assert.Contains("object-src 'none'", open);
    }
}
