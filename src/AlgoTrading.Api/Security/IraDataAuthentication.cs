using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.DataGateway;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Security;

/// <summary>
/// The data token's own authentication scheme: Ira's server's <c>Authorization: Bearer irad_…</c>, accepted by the
/// read-only data gateway (<c>GET api/data/…</c>) alone.
/// </summary>
/// <remarks>
/// <para>
/// Why it opens nothing else, three ways over. The scheme is not the default one, so no endpoint consults it unless its
/// policy names it, and only <see cref="AuthorizationPolicies.IraData"/> does, which only <c>DataGatewayController</c>
/// carries (a test walks every controller to keep it so). The console's JWT handler leaves a bearer that starts with
/// <c>irad_</c> alone (<see cref="CarriesDataToken"/>), so on every other endpoint a data token is no credential at
/// all: 401, as with none. And the principal it builds has no user id and no role, so a policy that asked for a role or
/// an endpoint that scopes by account would find nobody in it.
/// </para>
/// <para>
/// Not a Service-role account with a scope: a Service JWT passes the platform's fallback policy and every
/// <c>Roles = Admin,Service</c> endpoint, which include writes (the engine's ticks, the Dhan recorders' rows). A scope
/// claim would have to be remembered on each of them; a scheme of its own cannot be forgotten.
/// </para>
/// </remarks>
public static class IraDataAuthentication
{
    public const string Scheme = "IraData";

    /// <summary>The data token's row id, on the principal the scheme builds; the policy requires it.</summary>
    public const string TokenIdClaim = "ira:data-token";

    /// <summary>What the admin called the token.</summary>
    public const string LabelClaim = "ira:data-label";

    /// <summary>What the token may read, one claim per scope (<see cref="DataGatewayScopes"/>).</summary>
    public const string ScopeClaim = "ira:data-scope";

    public const string RefusedText = "This data token was not accepted: it is unknown or revoked, or the admin who made it is no longer an admin. Ask the owner for a new one.";

    public const string ExpiredText = "This data token has expired. Ask the owner for a new one.";

    /// <summary>Where the handler leaves its refusal for the challenge to put into words.</summary>
    private const string RefusalItem = "ira-data-refusal";

    public static AuthenticationBuilder AddIraDataTokens(this AuthenticationBuilder builder) =>
        builder.AddScheme<AuthenticationSchemeOptions, IraDataTokenHandler>(Scheme, "Ira data token", _ => { });

    /// <summary>
    /// Whether the request's bearer is a data token (it starts with <c>irad_</c>): the console's JWT handler then leaves
    /// it alone, neither validating nor logging it.
    /// </summary>
    public static bool CarriesDataToken(HttpRequest request) => IraDataTokens.FromAuthorization(request.Headers.Authorization) is not null;

    /// <summary>The data token a request was authenticated with, from the principal the scheme built; null for any other.</summary>
    public static long? DataTokenId(this ClaimsPrincipal principal) =>
        long.TryParse(principal.FindFirstValue(TokenIdClaim), NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null;

    /// <summary>The scopes of the data token a request was authenticated with; empty for any other caller.</summary>
    public static IReadOnlyList<string> DataScopes(this ClaimsPrincipal principal) =>
        DataGatewayScopes.All.Where(s => principal.HasClaim(ScopeClaim, s)).ToList();

    internal static void Remember(HttpContext context, IraDataRefusal refusal) => context.Items[RefusalItem] = refusal;

    internal static string Words(HttpContext context) => context.Items.TryGetValue(RefusalItem, out var value) && value is IraDataRefusal refusal
        ? refusal switch
        {
            IraDataRefusal.Expired => ExpiredText,
            IraDataRefusal.Off => IraDataTokens.OffText,
            _ => RefusedText,
        }
        : "The data gateway takes an Ira data token: Authorization: Bearer irad_…";
}

/// <summary>Reads a data token, checks it against its stored hash, its expiry and its maker's account.</summary>
public sealed class IraDataTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? token = IraDataTokens.FromAuthorization(Request.Headers.Authorization);
        if (token is null) return AuthenticateResult.NoResult();

        var tokens = Context.RequestServices.GetRequiredService<IraDataTokens>();
        var (caller, refusal) = await tokens.AuthenticateAsync(token, Context.RequestAborted);
        if (caller is null)
        {
            IraDataAuthentication.Remember(Context, refusal);
            return AuthenticateResult.Fail("The data token is unknown, revoked or expired, its maker is not an active admin, or the gateway is off.");
        }

        // No NameIdentifier and no role, on purpose: this caller is not an account.
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, $"Ira data #{caller.TokenId.ToString(CultureInfo.InvariantCulture)} ({caller.Label})"),
                new Claim(IraDataAuthentication.TokenIdClaim, caller.TokenId.ToString(CultureInfo.InvariantCulture)),
                new Claim(IraDataAuthentication.LabelClaim, caller.Label),
                .. caller.Scopes.Select(s => new Claim(IraDataAuthentication.ScopeClaim, s)),
            ],
            IraDataAuthentication.Scheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), IraDataAuthentication.Scheme));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        string words = IraDataAuthentication.Words(Context);
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"ira-data\"";
        Response.Headers.CacheControl = "no-store";
        await Response.WriteAsJsonAsync(new { error = words });

        Context.Describe($"{DataGatewayCallFilter.Summary(Request)} (refused: {words})");
        await ActivityLogMiddleware.RecordRefusedDataCallAsync(Context, Logger);
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await Response.WriteAsJsonAsync(new { error = IraDataAuthentication.RefusedText });
    }
}
