using System.Security.Claims;
using AlgoTrading.Api.Security;
using AlgoTrading.Application.Providers;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services;

/// <summary>Applies the same state and browser binding to every shared broker login entry point.</summary>
public sealed class BrokerOAuthFlow(BrokerOAuthStates states, IProviderRegistry registry, TradingDbContext db, TimeProvider? time = null)
{
    public Task<string> BeginAsync(HttpContext context, IBrokerProvider broker, CancellationToken cancellationToken) =>
        BeginAsync(context, broker.Descriptor.Key, state => broker.GetAuthUrlAsync(state, cancellationToken: cancellationToken), cancellationToken);

    /// <summary>
    /// The same binding for a connector that signs in through its own login flow
    /// (<see cref="IStatefulProviderLoginFlow"/>) rather than the broker registry.
    /// </summary>
    public async Task<string> BeginAsync(HttpContext context, string providerKey, Func<string, Task<string>> loginUrl, CancellationToken cancellationToken)
    {
        if (!context.User.IsInRole(UserRoles.Admin) || context.User.GetUserId() is not long userId ||
            context.User.GetSessionId() is not Guid sessionId ||
            !long.TryParse(context.User.FindFirstValue("iat"), out long issuedAt) ||
            !long.TryParse(context.User.FindFirstValue("exp"), out long expires))
            throw new InvalidOperationException("Sign in as an administrator before connecting the broker.");

        var issued = states.Issue(userId, sessionId, providerKey, issuedAt, DateTimeOffset.FromUnixTimeSeconds(expires));
        string url = await loginUrl(issued.State);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Cookies.Append(BrokerOAuthStates.CookieName, issued.BrowserSecret, Cookie(context.Request, BrokerOAuthStates.Lifetime));
        return url;
    }

    public async Task<IBrokerProvider> CompleteAsync(HttpContext context, string? state, CancellationToken cancellationToken)
    {
        string providerKey = await ConsumeAsync(context, state, expectedProviderKey: null, cancellationToken);

        // Use the initiating provider, even if the default routing changed during the login.
        return registry.GetBrokerProvider(providerKey);
    }

    /// <summary>
    /// Takes the pending sign-in <paramref name="state"/> names, once, from the
    /// browser that started it, and checks that the administrator who started it
    /// still is one. Returns the connector it was started for.
    /// </summary>
    /// <param name="expectedProviderKey">
    /// The connector whose callback this is, or null for the shared broker
    /// callback. A state started for another connector is refused (and spent).
    /// </param>
    public async Task<string> ConsumeAsync(HttpContext context, string? state, string? expectedProviderKey, CancellationToken cancellationToken)
    {
        var pending = states.Consume(state, context.Request.Cookies[BrokerOAuthStates.CookieName]);
        if (pending is null) throw new InvalidOperationException("This broker sign-in is missing, expired, already used, or belongs to another browser. Press Connect again.");
        context.Response.Cookies.Delete(BrokerOAuthStates.CookieName, Cookie(context.Request, null));
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";

        if (expectedProviderKey is not null && !string.Equals(pending.ProviderKey, expectedProviderKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This sign-in was started for another connector. Press Connect again on the connector you want.");

        var session = await db.UserSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == pending.SessionId && s.UserId == pending.UserId, cancellationToken);
        var user = await db.AppUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == pending.UserId, cancellationToken);
        if (session is null || session.RevokedUtc != null || session.ExpiresUtc <= (time ?? TimeProvider.System).GetUtcNow().UtcDateTime ||
            user is null || !user.IsActive || user.Role != UserRoles.Admin ||
            (user.TokensValidFromUtc is { } cutoff && new DateTimeOffset(DateTime.SpecifyKind(cutoff, DateTimeKind.Utc)).ToUnixTimeSeconds() >= pending.IssuedAt))
            throw new InvalidOperationException("The administrator session that started this sign-in is no longer valid. Sign in and press Connect again.");

        return pending.ProviderKey;
    }

    private static CookieOptions Cookie(HttpRequest request, TimeSpan? maxAge) => new()
    {
        HttpOnly = true,
        Secure = request.IsHttps,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = maxAge,
        IsEssential = true,
    };
}
