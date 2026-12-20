using System.Globalization;
using AlgoTrading.Api.Security;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// What every gateway call goes through after its token is accepted: the token's rate limits, a sentence for the
/// activity log, the token's scopes, and the read-only, time-limited transaction its queries run in.
/// </summary>
/// <remarks>
/// <para>
/// A resource filter, so it wraps the whole call, binding and the answer's writing included: the in-flight permit is
/// held until the answer is written, and the transaction is rolled back after it.
/// </para>
/// <para>
/// The scope is checked against the action's own route, not the request's path, so no casing or trailing slash slips
/// past it, and after the rate limit, so calls a token may not make still count against it. An endpoint that no scope
/// names (<see cref="DataGatewayScopes.Endpoints"/>) is refused to every token.
/// </para>
/// </remarks>
public sealed class DataGatewayCallFilter(
    DataGatewayLimiter limiter,
    TradingDbContext db,
    IOptionsMonitor<DataGatewayOptions> options) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;

        // The policy already required it; without it there is nothing to count the call against.
        if (http.User.DataTokenId() is not long tokenId)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        string id = tokenId.ToString(CultureInfo.InvariantCulture);
        http.Describe(Summary(http.Request), "ira-data-token", id);

        using var lease = limiter.Acquire(tokenId);
        if (!lease.IsAcquired)
        {
            int wait = DataGatewayLimiter.RetryAfterSeconds(lease);
            http.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
            var o = options.CurrentValue;
            context.Result = DataGatewayJson.Result(StatusCodes.Status429TooManyRequests, new
            {
                error = $"Too many calls: a data token may make {o.RequestsPerMinute} a minute and {o.ConcurrentPerToken} at once. Wait {wait} s.",
                retryAfterSeconds = wait,
            });
            return;
        }

        string endpoint = Endpoint(context.ActionDescriptor.AttributeRouteInfo?.Template);
        var scopes = http.User.DataScopes();
        if (!DataGatewayScopes.Opens(scopes, endpoint))
        {
            string words = OutsideScopes(endpoint, scopes);
            http.Describe($"{Summary(http.Request)} (refused: outside the token's scopes)", "ira-data-token", id);
            context.Result = DataGatewayJson.Result(StatusCodes.Status403Forbidden, new { error = words });
            return;
        }

        await using var scope = await DataGatewayReadScope.BeginAsync(db, options.CurrentValue.StatementTimeoutMs, http.RequestAborted);
        await next();
    }

    /// <summary>The endpoint an action answers, from its route template: <c>api/data/news</c> is <c>news</c>.</summary>
    internal static string Endpoint(string? template)
    {
        string route = (template ?? string.Empty).Trim('/');
        string prefix = DataGatewayRoutes.Prefix.TrimStart('/');
        return route.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase) ? route[(prefix.Length + 1)..].ToLowerInvariant() : string.Empty;
    }

    /// <summary>"This token does not open /api/data/server. Its scopes: desk, market."</summary>
    internal static string OutsideScopes(string endpoint, IReadOnlyList<string> scopes) =>
        $"This token does not open {DataGatewayRoutes.Prefix}/{endpoint}. Its scopes: {(scopes.Count == 0 ? "none" : string.Join(", ", scopes))}.";

    /// <summary>"news q=reliance order&amp;limit=10": the endpoint and what was asked, for the activity log's row.</summary>
    internal static string Summary(HttpRequest request)
    {
        string path = request.Path.Value ?? string.Empty;
        string endpoint = path.StartsWith(DataGatewayRoutes.Prefix + "/", StringComparison.OrdinalIgnoreCase)
            ? path[(DataGatewayRoutes.Prefix.Length + 1)..]
            : path;
        string query = Uri.UnescapeDataString((request.QueryString.Value?.TrimStart('?') ?? string.Empty).Replace('+', ' '));
        string text = query.Length == 0 ? $"Ira data: {endpoint}" : $"Ira data: {endpoint} {query}";
        return text.Length <= 500 ? text : text[..499] + "…";
    }
}

/// <summary>Where the gateway lives.</summary>
public static class DataGatewayRoutes
{
    /// <summary>Every gateway endpoint is under this path, and nothing else is.</summary>
    public const string Prefix = "/api/data";

    /// <summary>Whether <paramref name="path"/> is a gateway endpoint's: <c>/api/data</c> or under it, any casing.</summary>
    public static bool IsGateway(string? path) =>
        path is not null
        && path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
        && (path.Length == Prefix.Length || path[Prefix.Length] == '/');
}
