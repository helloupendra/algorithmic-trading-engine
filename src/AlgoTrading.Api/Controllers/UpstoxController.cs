using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services;
using AlgoTrading.Infrastructure.Providers.Upstox;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// The things about Upstox that are its own: the sign-in's callback, and a
/// read-only look at the account the desk would trade in. Credentials, Connect
/// and Disconnect go through the shared connector paths like every vendor's.
/// </summary>
/// <remarks>
/// Nothing here can place, change or cancel an order. Authorization is per
/// action: the callback is open to the browser, everything else is admin only.
/// </remarks>
[Authorize]
[ApiController]
[Route("api/[controller]")]
public class UpstoxController : ControllerBase
{
    private readonly UpstoxLoginFlow _login;
    private readonly UpstoxApiClient _api;
    private readonly BrokerOAuthFlow _oauth;

    public UpstoxController(UpstoxLoginFlow login, UpstoxApiClient api, BrokerOAuthFlow oauth)
    {
        _login = login;
        _api = api;
        _oauth = oauth;
    }

    /// <summary>
    /// Where Upstox sends the browser after the daily sign-in: the redirect URL
    /// registered on the Upstox app. Open to the browser, because Upstox's
    /// redirect carries no platform login. The state must be one this browser's
    /// administrator started with Connect, unused and under ten minutes old, or
    /// the code is never exchanged.
    /// </summary>
    [HttpGet("callback")]
    [AllowAnonymous]
    public async Task<IActionResult> Callback([FromQuery] string? code, [FromQuery] string? state, CancellationToken cancellationToken)
    {
        try
        {
            await _oauth.ConsumeAsync(HttpContext, state, UpstoxProvider.Key, cancellationToken);
            await _login.CompleteAsync(code ?? string.Empty, cancellationToken);
            return Redirect($"/system/connectors/{UpstoxProvider.Key}?connected=1");
        }
        catch (InvalidOperationException ex)
        {
            return Redirect($"/system/connectors/{UpstoxProvider.Key}?connected=0&reason={Uri.EscapeDataString(ex.Message)}");
        }
    }

    /// <summary>
    /// Is the token accepted, until when, and what may the account trade?
    /// Answered from Upstox's own profile, so "connected" is never mistaken for
    /// "working".
    /// </summary>
    [HttpGet("status")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Status(CancellationToken cancellationToken)
    {
        try
        {
            var (_, expiresUtc) = await _api.ResolveTokenAsync(cancellationToken);
            var profile = await _api.ProfileAsync(cancellationToken);
            return Ok(new { ok = true, expiresUtc, profile });
        }
        catch (UpstoxApiException ex)
        {
            // The problem is the answer: shown as state, not as a failed request.
            return Ok(new { ok = false, authFailure = ex.IsAuthFailure, errorCode = ex.ErrorCode, error = ex.Message });
        }
    }

    /// <summary>
    /// Funds, positions and holdings, read from Upstox now. Read when the page
    /// asks, never polled: four calls each time.
    /// </summary>
    [HttpGet("account")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Account(CancellationToken cancellationToken)
    {
        try
        {
            var account = await _api.ReadAccountAsync(cancellationToken);
            return Ok(new
            {
                ok = true,
                readUtc = account.ReadUtc,
                profile = account.Profile,
                funds = account.Funds,
                fundsNote = account.FundsNote,
                positions = account.Positions,
                holdings = account.Holdings,
            });
        }
        catch (UpstoxApiException ex)
        {
            return Ok(new { ok = false, authFailure = ex.IsAuthFailure, errorCode = ex.ErrorCode, error = ex.Message });
        }
    }
}
