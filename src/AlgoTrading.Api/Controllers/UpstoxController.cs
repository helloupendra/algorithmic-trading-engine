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
/// Orders go only through the routes under <c>orders/</c>, each admin only, and
/// are refused unless switched on. Authorization is per action: the callback is
/// open to the browser, everything else is admin only.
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

    /// <summary>
    /// The Test API section: is the app set up, is there a token for today, and
    /// the account's profile as Upstox answers it now. One call to Upstox.
    /// </summary>
    [HttpGet("test")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Test(CancellationToken cancellationToken) =>
        Ok(await UpstoxSelfTest.RunAsync(_login, _api, TimeProvider.System, cancellationToken));

    /// <summary>The body of <see cref="SaveToken"/>.</summary>
    public sealed record TokenBody(string? AccessToken);

    /// <summary>
    /// Connects with an access token made outside Connect, pasted on the page.
    /// Upstox is asked whose it is first; nothing is saved if Upstox refuses it or
    /// it is another account than the one pinned. The token is never answered back.
    /// </summary>
    [HttpPost("token")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> SaveToken([FromBody] TokenBody? body, CancellationToken cancellationToken)
    {
        string? token = UpstoxLoginFlow.CleanToken(body?.AccessToken);
        if (token is null)
            return BadRequest(new { message = "That is not an Upstox access token. Paste the whole token and nothing else." });

        try
        {
            var check = await _api.CheckTokenAsync(token, cancellationToken);
            var signIn = await _login.SaveCheckedTokenAsync(token, check.UserId, cancellationToken);
            return Ok(new { ok = true, expiresUtc = signIn.ExpiresUtc, profile = check.Profile });
        }
        catch (UpstoxApiException ex)
        {
            return Ok(new { ok = false, errorCode = ex.ErrorCode, error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Ok(new { ok = false, errorCode = (string?)null, error = ex.Message });
        }
    }

    // ------------------------------------------------------------- orders

    /// <summary>The words the test order must carry, typed by a person, so it is never sent by accident.</summary>
    public const string TestOrderConfirmation = "SEND A REAL ORDER";

    /// <summary>Whether orders could be sent now, and under which rules. Makes no call to Upstox.</summary>
    [HttpGet("orders/readiness")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> OrderReadiness(
        [FromServices] UpstoxOrderClient orders,
        [FromServices] UpstoxInstruments instruments,
        [FromServices] Microsoft.Extensions.Options.IOptionsMonitor<UpstoxSettings> settings,
        CancellationToken cancellationToken)
    {
        var rules = settings.CurrentValue.Orders;
        bool signedIn;
        try
        {
            await _api.ResolveTokenAsync(cancellationToken);
            signedIn = true;
        }
        catch (UpstoxApiException)
        {
            signedIn = false;
        }

        var loaded = instruments.Loaded;
        return Ok(new
        {
            enabled = rules.Enabled,
            signedIn,
            product = rules.Product,
            maxLots = rules.MaxLots,
            maxOrdersPerDay = rules.MaxOrdersPerDay,
            placedToday = orders.PlacedToday,
            algoNameSet = !string.IsNullOrWhiteSpace(rules.AlgoName),
            instrumentsReadUtc = loaded?.ReadUtc,
            instrumentCount = loaded?.Count,
            testConfirmation = TestOrderConfirmation,
        });
    }

    /// <summary>Which Upstox contract a desk symbol is, with its lot size and tick.</summary>
    [HttpGet("instruments/resolve")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Resolve([FromQuery] string? symbol, [FromServices] UpstoxInstruments instruments, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return BadRequest(new { message = "Give a symbol, e.g. NSE:NIFTY25DEC26000CE." });
        try
        {
            var instrument = await instruments.ResolveAsync(symbol.Trim(), cancellationToken);
            return instrument is null
                ? NotFound(new { message = $"Upstox lists no index option for {symbol} today." })
                : Ok(instrument);
        }
        catch (UpstoxApiException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>Today's orders on the account, as Upstox reports them.</summary>
    [HttpGet("orders")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Orders([FromServices] UpstoxOrderClient orders, CancellationToken cancellationToken)
    {
        try
        {
            var book = await orders.GetOrderBookAsync(cancellationToken);
            var trades = await orders.GetTradesAsync(cancellationToken);
            return Ok(new { ok = true, orders = book, trades });
        }
        catch (UpstoxApiException ex)
        {
            return Ok(new { ok = false, authFailure = ex.IsAuthFailure, errorCode = ex.ErrorCode, error = ex.Message });
        }
    }

    /// <summary>Cancels one open order. Allowed with orders switched off: it only takes risk away.</summary>
    [HttpPost("orders/{orderId}/cancel")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Cancel(string orderId, [FromServices] UpstoxOrderClient orders, CancellationToken cancellationToken)
    {
        try
        {
            string id = await orders.CancelAsync(orderId, cancellationToken);
            return Ok(new { ok = true, orderId = id, message = $"Upstox accepted the cancel of {id}." });
        }
        catch (UpstoxOrderRefusedException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (UpstoxApiException ex)
        {
            return Ok(new { ok = false, authFailure = ex.IsAuthFailure, errorCode = ex.ErrorCode, error = ex.Message });
        }
    }

    public sealed record TestOrderBody(string? Symbol, decimal LimitPrice, string? Confirm);

    /// <summary>
    /// The proof that the order path works end to end: one real limit BUY of one
    /// lot, at a price the operator picks below the market so it rests unfilled,
    /// then cancelled at once. Upstox's answers at each step are the result.
    /// </summary>
    /// <remarks>
    /// A real order at the exchange: it passes every rule a strategy's order
    /// would, needs orders switched on, and needs <see cref="TestOrderConfirmation"/>
    /// typed in. If the price is at or above the offer it fills, and the account
    /// then holds that lot: the answer says so.
    /// </remarks>
    [HttpPost("orders/test")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> TestOrder([FromBody] TestOrderBody body, [FromServices] UpstoxOrderClient orders, CancellationToken cancellationToken)
    {
        if (!string.Equals(body.Confirm?.Trim(), TestOrderConfirmation, StringComparison.Ordinal))
            return BadRequest(new { message = $"Type \"{TestOrderConfirmation}\" to send a real order to Upstox." });

        var steps = new List<string>();
        UpstoxPlacedOrder placed;
        try
        {
            placed = await orders.PlaceLimitAsync(new UpstoxOrderRequest(body.Symbol ?? string.Empty, "BUY", 1, body.LimitPrice), cancellationToken);
        }
        catch (UpstoxOrderRefusedException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (UpstoxOrderUnknownException ex)
        {
            return Ok(new { ok = false, tag = ex.Tag, error = ex.Message, steps });
        }
        catch (UpstoxApiException ex)
        {
            return Ok(new { ok = false, authFailure = ex.IsAuthFailure, errorCode = ex.ErrorCode, error = ex.Message, steps });
        }

        steps.Add($"Placed: BUY {placed.Quantity} {placed.TradingSymbol} at ₹{placed.LimitPrice} (limit), tag {placed.Tag}, order {string.Join(", ", placed.OrderIds)}.");

        UpstoxOrder? last = null;
        bool filled = false;
        try
        {
            foreach (string id in placed.OrderIds)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                var now = await orders.GetOrderAsync(id, cancellationToken);
                steps.Add($"Order {id} after 2 s: {now?.Status ?? "not found"}{(string.IsNullOrEmpty(now?.StatusMessage) ? string.Empty : $" ({now!.StatusMessage})")}.");

                if (now is { IsFinal: false })
                {
                    await orders.CancelAsync(id, cancellationToken);
                    steps.Add($"Cancel sent for {id}.");
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    now = await orders.GetOrderAsync(id, cancellationToken);
                    steps.Add($"Order {id} now: {now?.Status ?? "not found"}.");
                }

                filled |= now?.Status == "complete" || (now?.FilledQuantity ?? 0) > 0;
                last = now;
            }
        }
        catch (Exception ex) when (ex is UpstoxApiException or UpstoxOrderRefusedException)
        {
            steps.Add($"Stopped: {ex.Message} Check the order book on this page and cancel by hand if it is still open.");
            return Ok(new { ok = false, error = ex.Message, tag = placed.Tag, steps });
        }

        if (filled)
            steps.Add("It filled: the account now holds this lot. Sell it yourself on Upstox.");

        return Ok(new
        {
            ok = !filled && last?.Status is "cancelled" or "rejected",
            filled,
            tag = placed.Tag,
            finalStatus = last?.Status,
            steps,
        });
    }
}
