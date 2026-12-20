using System.Globalization;
using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.DataGateway;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// The data gateway's tokens, from the console's side: listed, made and revoked by an admin. A token is the credential
/// Ira's server reads <c>GET api/data/…</c> with (<see cref="DataGatewayController"/>), which the console's sign-in
/// does not open.
/// </summary>
/// <remarks>
/// Admin-only. The tokens are the desk's, not one admin's: any admin sees and revokes any of them, so a token made by
/// someone who has left can still be cut off. A token is shown once, in the answer that made it; the desk keeps its
/// SHA-256 (<see cref="IraDataTokens"/>). Making and revoking are in the activity log, the token never.
/// </remarks>
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[ApiController]
[Route("api/Ira/data-tokens")]
public sealed class IraDataTokensController(IraDataTokens tokens, IOptionsMonitor<DataGatewayOptions> options) : ControllerBase
{
    /// <summary>Whether the gateway is on, how many tokens the desk may hold, and every token not revoked (never a token itself).</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var o = options.CurrentValue;
        return Ok(new IraDataTokensView(o.Enabled, Math.Max(1, o.MaxTokens), await tokens.ListAsync(cancellationToken)));
    }

    /// <summary>
    /// Makes a token, named as asked, opening <c>scopes</c> (<c>desk</c>, <c>market</c>, <c>server</c>; all of them
    /// when left out), working for <c>expiresInDays</c> (1–366) or until revoked when that is left out. The answer
    /// holds the token (<c>token</c>), the only time it is ever shown: it is not stored, logged or kept in the activity
    /// log. 409 when the gateway is off, the name is missing or too long, a scope is unknown or none is given, the
    /// expiry is out of range, or the desk already holds the most allowed.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] IraDataTokenCreateRequest? body, CancellationToken cancellationToken)
    {
        var (made, error) = await tokens.CreateAsync(User.GetRequiredUserId(), User.GetUserName() ?? "admin", body?.Label, body?.ExpiresInDays,
            body?.Scopes, cancellationToken);
        if (made is null) return Conflict(new { error });

        string id = made.Token.Id.ToString(CultureInfo.InvariantCulture);
        HttpContext.Describe($"Made Ira data token #{id} ({made.Token.Label}), scopes {string.Join(", ", made.Token.Scopes)}, " +
            $"expires {made.Token.ExpiresUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "never"}.", "ira-data-token", id);
        return Ok(new IraDataTokenMadeView(made.Token.Id, made.Token.Label, made.Token.CreatedUtc, made.Token.ExpiresUtc, made.Token.Scopes, made.Secret));
    }

    /// <summary>Revokes a token: refused from the next request on. 404 when there is no such token, or it is revoked already.</summary>
    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Revoke(long id, CancellationToken cancellationToken)
    {
        var revoked = await tokens.RevokeAsync(id, User.GetUserName() ?? "admin", cancellationToken);
        if (revoked is null) return NotFound(new { error = $"No working data token #{id}." });

        HttpContext.Describe($"Revoked Ira data token #{id} ({revoked.Label}, scopes {string.Join(", ", revoked.Scopes)}).", "ira-data-token",
            id.ToString(CultureInfo.InvariantCulture));
        return Ok(revoked);
    }
}

/// <summary>A new token's name ("Ira server") and, optionally, the days it works for and its scopes (all when left out).</summary>
public sealed record IraDataTokenCreateRequest(string? Label, int? ExpiresInDays, IReadOnlyList<string?>? Scopes = null);

/// <summary>The tokens box: whether the gateway is on, how many working tokens the desk may hold, and the tokens.</summary>
public sealed record IraDataTokensView(bool Enabled, int MaxTokens, IReadOnlyList<IraDataTokenView> Tokens);

/// <summary>A token just made: its row and, this once, the token itself.</summary>
public sealed record IraDataTokenMadeView(long Id, string Label, DateTime CreatedUtc, DateTime? ExpiresUtc, IReadOnlyList<string> Scopes, string Token);
