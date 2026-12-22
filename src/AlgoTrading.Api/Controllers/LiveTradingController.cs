using System.Globalization;
using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.LiveTrading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// Trade → Live: which scripts trade at the broker (Off, Shadow, Live, and how
/// many lots), the live ledger, and the live trading log with its download.
/// Admin only. Docs: docs/modules/upstox_connector.md, part 3.
/// </summary>
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[ApiController]
[Route("api/LiveTrading")]
public sealed class LiveTradingController(LiveTradingDesk desk, LiveTradeLog log) : ControllerBase
{
    public sealed record RouteRequest(long UserId, string StrategyName, string Mode, int Lots);

    public sealed record ScriptRequest(long UserId, string StrategyName);

    public sealed record CloseAllRequest(string Mode, string Confirm);

    [HttpGet("overview")]
    public async Task<ActionResult<LiveOverview>> Overview(CancellationToken cancellationToken) =>
        Ok(await desk.OverviewAsync(cancellationToken));

    /// <summary>Sets a script to Off, Shadow or Live, with its lots. Logged as an owner action.</summary>
    [HttpPut("routes")]
    public async Task<IActionResult> SetRoute([FromBody] RouteRequest request, CancellationToken cancellationToken)
    {
        string by = By();
        var (route, error, note) = await desk.SetRouteAsync(request.UserId, request.StrategyName, request.Mode, request.Lots, by, cancellationToken);
        if (route is null) return BadRequest(new { message = error });

        HttpContext.Describe($"Live trading: {request.StrategyName} (account {request.UserId}) set to {route.Mode}, {route.Lots} lot.", "live-route",
            route.Id.ToString(CultureInfo.InvariantCulture));
        return Ok(new { route.UserId, route.StrategyName, route.Mode, route.Lots, route.HaltReason, note });
    }

    /// <summary>Lets a stopped script take new orders again.</summary>
    [HttpPost("routes/clear-halt")]
    public async Task<IActionResult> ClearHalt([FromBody] ScriptRequest request, CancellationToken cancellationToken)
    {
        bool cleared = await desk.ClearHaltAsync(request.UserId, request.StrategyName, By(), cancellationToken);
        if (!cleared) return NotFound(new { message = "That script is not stopped." });
        HttpContext.Describe($"Live trading: cleared the stop of {request.StrategyName} (account {request.UserId}).", "live-route");
        return Ok(new { cleared });
    }

    /// <summary>Closes every open position of one mode. The body must say CLOSE ALL.</summary>
    [HttpPost("close-all")]
    public async Task<IActionResult> CloseAll([FromBody] CloseAllRequest request, CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Confirm?.Trim(), "CLOSE ALL", StringComparison.Ordinal))
            return BadRequest(new { message = "Type CLOSE ALL to close every position." });

        int queued = await desk.CloseAllAsync(request.Mode, By(), cancellationToken);
        HttpContext.Describe($"Live trading: close all {request.Mode} positions ({queued}).", "live-route");
        return Ok(new { queued });
    }

    /// <summary>One day's log, oldest first. With <paramref name="afterId"/>, only what came after it (the page's live tail).</summary>
    [HttpGet("log")]
    public async Task<IActionResult> Log([FromQuery] string? day, [FromQuery] string? strategy, [FromQuery] string? mode, [FromQuery] long? afterId, CancellationToken cancellationToken)
    {
        if (ParseDay(day) is not { } date) return BadRequest(new { message = "day is yyyy-MM-dd." });
        var lines = await desk.LogAsync(date, strategy, mode, afterId, cancellationToken);
        return Ok(new { day = date, lines, limit = LiveTradingDesk.MaxLogLines });
    }

    [HttpGet("log/days")]
    public async Task<IActionResult> Days(CancellationToken cancellationToken) =>
        Ok(new { days = await desk.DaysAsync(cancellationToken) });

    /// <summary>One day's log as a CSV or JSON file.</summary>
    [HttpGet("log/download")]
    public async Task<IActionResult> Download([FromQuery] string? day, [FromQuery] string? format, CancellationToken cancellationToken)
    {
        if (ParseDay(day) is not { } date) return BadRequest(new { message = "day is yyyy-MM-dd." });
        var (bytes, contentType, fileName) = await desk.DownloadAsync(date, format, cancellationToken);
        return File(bytes, contentType, fileName);
    }

    private DateOnly? ParseDay(string? day)
    {
        if (string.IsNullOrWhiteSpace(day)) return log.TodayIst;
        return DateOnly.TryParseExact(day.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    private string By() => User.GetUserName() ?? User.Identity?.Name ?? "admin";
}
