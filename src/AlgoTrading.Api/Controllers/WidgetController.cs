using AlgoTrading.Api.Services.Widget;
using AlgoTrading.Contracts.Widget;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// The price widgets' feed: NIFTY 50, BANK NIFTY, SENSEX and GIFT Nifty for the
/// macOS menu bar, the Android and iOS home screens and the Windows strip.
/// </summary>
/// <remarks>
/// A widget cannot sign in the way the console does: it has no screen for a
/// password and must keep working for weeks. So this one route takes a device key
/// instead of a session — one key per device in WIDGET_KEYS, so a lost phone is one
/// key removed — and answers with prices only. Nothing here reads or changes an
/// order, a position or an account. docs/widget-api.md describes the answer.
/// </remarks>
[ApiController]
[Route("api/widget")]
[AllowAnonymous]
public class WidgetController : ControllerBase
{
    public const string KeyHeader = "X-Widget-Key";

    private readonly WidgetQuotesService _quotes;
    private readonly IConfiguration _configuration;

    public WidgetController(WidgetQuotesService quotes, IConfiguration configuration)
    {
        _quotes = quotes;
        _configuration = configuration;
    }

    /// <summary>The three indices, GIFT Nifty and the market's state.</summary>
    [HttpGet("quotes")]
    public async Task<ActionResult<WidgetQuotesResponse>> Quotes(CancellationToken cancellationToken)
    {
        var keys = WidgetQuotes.ParseKeys(_configuration["WIDGET_KEYS"]);
        if (!WidgetQuotes.KeyMatches(Request.Headers[KeyHeader].ToString(), keys))
            return Unauthorized();

        Response.Headers.CacheControl = "no-store";
        return Ok(await _quotes.GetAsync(cancellationToken));
    }
}
