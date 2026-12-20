using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services.DataGateway;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// The read-only data gateway Ira's server, and any reader the owner gives a token to (Muse), asks the desk's data
/// through: news, movers, company info, indicators, the option chain, prices, the desk today, its live runs, open
/// positions, incidents and risk, the paper runs' history and the desk server's own health, each a compact JSON answer
/// with its data's own time and source.
/// docs/modules/ira_data_gateway.md.
/// </summary>
/// <remarks>
/// <para>
/// Opened by a data token alone (<see cref="AuthorizationPolicies.IraData"/>): the console's JWT and the phone token do
/// not open it, and a data token opens nothing else (<see cref="IraDataAuthentication"/>). Every action is a GET, and
/// its queries run in a READ ONLY transaction with a statement timeout (<see cref="DataGatewayCallFilter"/>), so the
/// gateway cannot write even by mistake, and cannot hold the database for long. Every call is in the activity log.
/// A token opens only the endpoints of its scopes (<see cref="DataGatewayScopes"/>): 403 for the rest.
/// </para>
/// <para>
/// Not an <c>[ApiController]</c>: parameters are read as text and checked by <see cref="DataGatewayQuery"/>, so a
/// refusal is always <c>{ error }</c> in words a model can act on, never a problem document.
/// </para>
/// </remarks>
[Authorize(Policy = AuthorizationPolicies.IraData)]
[Route("api/data")]
[ServiceFilter(typeof(DataGatewayCallFilter))]
public sealed class DataGatewayController(IOptionsMonitor<DataGatewayOptions> options, TimeProvider? time = null) : ControllerBase
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Every endpoint the token's scopes open, what it answers and takes, and the coverage of the data behind it.</summary>
    [HttpGet("catalog")]
    public Task<IActionResult> Catalog([FromServices] GatewayCatalog catalog, CancellationToken cancellationToken) =>
        AnswerAsync((query, ct) => catalog.ReadAsync(query, User.DataScopes(), ct), cancellationToken);

    /// <summary>Dhan's headlines: <c>q</c> (full-text), <c>symbol</c>, <c>sentiment</c>, <c>from</c>, <c>to</c>, <c>limit</c>.</summary>
    [HttpGet("news")]
    public Task<IActionResult> News([FromServices] GatewayNews news, CancellationToken cancellationToken) =>
        AnswerAsync(news.SearchAsync, cancellationToken);

    /// <summary>Dhan's market movers: <c>category</c>, <c>segment</c>, <c>at</c>, <c>limit</c>.</summary>
    [HttpGet("movers")]
    public Task<IActionResult> Movers([FromServices] GatewayMovers movers, CancellationToken cancellationToken) =>
        AnswerAsync(movers.ReadAsync, cancellationToken);

    /// <summary>An F&amp;O stock's fundamentals and holding changes: <c>symbol</c>, <c>weeks</c>.</summary>
    [HttpGet("company-info")]
    public Task<IActionResult> CompanyInfo([FromServices] GatewayCompanyInfo companyInfo, CancellationToken cancellationToken) =>
        AnswerAsync(companyInfo.ReadAsync, cancellationToken);

    /// <summary>Dhan's technical indicators: <c>symbol</c>, <c>interval</c>.</summary>
    [HttpGet("technical")]
    public Task<IActionResult> Technical([FromServices] GatewayTechnical technical, CancellationToken cancellationToken) =>
        AnswerAsync(technical.ReadAsync, cancellationToken);

    /// <summary>The option chain around the money: <c>underlying</c>, <c>expiry</c>, <c>at</c>, <c>strikes</c>.</summary>
    [HttpGet("option-chain")]
    public Task<IActionResult> OptionChain([FromServices] GatewayOptionChain chain, CancellationToken cancellationToken) =>
        AnswerAsync(chain.ReadAsync, cancellationToken);

    /// <summary>Prices by day or one day's bars: <c>symbol</c>, <c>interval</c>, <c>from</c>, <c>to</c>, <c>date</c>, <c>limit</c>.</summary>
    [HttpGet("price-history")]
    public Task<IActionResult> PriceHistory([FromServices] GatewayPriceHistory prices, CancellationToken cancellationToken) =>
        AnswerAsync(prices.ReadAsync, cancellationToken);

    /// <summary>The paper runs' P&amp;L: <c>view</c>, <c>from</c>, <c>to</c>, <c>date</c>, <c>strategy</c>, <c>account</c>, <c>limit</c>.</summary>
    [HttpGet("runs")]
    public Task<IActionResult> Runs([FromServices] GatewayRuns runs, CancellationToken cancellationToken) =>
        AnswerAsync(runs.ReadAsync, cancellationToken);

    /// <summary>The desk today: markets, each account's P&amp;L and the headline, kill switch, feeds' freshness, open incidents. No parameters.</summary>
    [HttpGet("desk")]
    public Task<IActionResult> Desk([FromServices] GatewayDesk desk, CancellationToken cancellationToken) =>
        AnswerAsync(desk.ReadAsync, cancellationToken);

    /// <summary>Today's runs with P&amp;L, lots, open legs and risk rules: <c>state</c>, <c>account</c>, <c>strategy</c>, <c>limit</c>.</summary>
    [HttpGet("live-runs")]
    public Task<IActionResult> LiveRuns([FromServices] GatewayLiveRuns liveRuns, CancellationToken cancellationToken) =>
        AnswerAsync(liveRuns.ReadAsync, cancellationToken);

    /// <summary>The open legs of today's runs: <c>account</c>, <c>strategy</c>, <c>underlying</c>, <c>limit</c>.</summary>
    [HttpGet("positions")]
    public Task<IActionResult> Positions([FromServices] GatewayPositions positions, CancellationToken cancellationToken) =>
        AnswerAsync(positions.ReadAsync, cancellationToken);

    /// <summary>Sentinel's incidents: <c>state</c>, <c>since</c>, <c>severity</c>, <c>limit</c>.</summary>
    [HttpGet("incidents")]
    public Task<IActionResult> Incidents([FromServices] GatewayIncidents incidents, CancellationToken cancellationToken) =>
        AnswerAsync(incidents.ReadAsync, cancellationToken);

    /// <summary>The kill switch, the limits, and each live run's net today against the daily-loss limit: <c>account</c>.</summary>
    [HttpGet("risk")]
    public Task<IActionResult> Risk([FromServices] GatewayRisk risk, CancellationToken cancellationToken) =>
        AnswerAsync(risk.ReadAsync, cancellationToken);

    /// <summary>The desk server's health and configuration: host, services, deploy, database, feeds, archive. No parameters.</summary>
    [HttpGet("server")]
    public Task<IActionResult> Server([FromServices] GatewayServer server, CancellationToken cancellationToken) =>
        AnswerAsync(server.ReadAsync, cancellationToken);

    /// <summary>
    /// Runs one endpoint's query and answers its envelope, or its refusal as <c>{ error }</c>: 400/404/429/502 as the
    /// query said, 503 when PostgreSQL stopped a query at the gateway's timeout.
    /// </summary>
    private async Task<IActionResult> AnswerAsync(
        Func<DataGatewayQuery, CancellationToken, Task<DataGatewayAnswer>> read, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            var answer = await read(new DataGatewayQuery(Request.Query, _time.GetUtcNow().UtcDateTime), cancellationToken);
            return DataGatewayJson.Result(StatusCodes.Status200OK, answer);
        }
        catch (DataGatewayRefusal refusal)
        {
            return DataGatewayJson.Result(refusal.Status, new { error = refusal.Message });
        }
        catch (Exception ex) when (DataGatewayReadScope.IsTimeout(ex) && !cancellationToken.IsCancellationRequested)
        {
            return DataGatewayJson.Result(StatusCodes.Status503ServiceUnavailable, new
            {
                error = $"That question took longer than the gateway allows ({options.CurrentValue.StatementTimeoutMs} ms) and was stopped. " +
                        "Ask a narrower one: fewer days, one symbol, a lower limit.",
            });
        }
    }
}
