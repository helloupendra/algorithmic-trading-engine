using AlgoTrading.Api.Security;
using AlgoTrading.Contracts.OptionChain;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Services.ChainMetrics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// The chain priced by the platform, once a minute: the smile and the term
/// structure on our own IV, open interest by strike and minute, the straddle
/// band, and what a day's recording is missing.
/// </summary>
/// <remarks>
/// Read from <c>option_chain_minutes</c>, which the API fills as captures land
/// and backfills from the recorded days (<see cref="OptionChainMetricsService"/>).
/// Live and replay are one read: <c>asOfUtc</c> moves the clock back. Read-only,
/// for anyone holding the market-data grant, like the chain page they sit on.
/// </remarks>
[Authorize]
[RequireModule(PlatformModules.MarketData)]
[ApiController]
[Route("api/OptionChain")]
public class OptionChainMetricsController : ControllerBase
{
    private readonly ChainMetricsReader _reader;
    private readonly TimeProvider _time;

    public OptionChainMetricsController(ChainMetricsReader reader, TimeProvider? time = null)
    {
        _reader = reader;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// The smile of one expiry at one minute (our IV by strike, the vendor's beside
    /// it, and the greeks), the term structure across the day's expiries, and the
    /// ATM IV through the session.
    /// </summary>
    /// <param name="expiry">Omitted: the nearest expiry priced on the clock's day.</param>
    /// <param name="asOfUtc">The replay clock; omitted, the newest minute.</param>
    [HttpGet("volatility")]
    public async Task<ActionResult<ChainVolatilityResponse>> GetVolatility(
        [FromQuery] string underlying,
        [FromQuery] DateOnly? expiry,
        [FromQuery] DateTime? asOfUtc,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(underlying))
            return BadRequest(new { message = "underlying is required." });
        return Ok(await _reader.GetVolatilityAsync(underlying, expiry, asOfUtc?.ToUniversalTime(), cancellationToken));
    }

    /// <summary>Open interest and its change by strike and minute through one session of one expiry.</summary>
    /// <param name="day">The IST session; omitted, the newest priced day.</param>
    /// <param name="margin">Strikes either side of the day's spot range (default 10, at most 30).</param>
    [HttpGet("heatmap")]
    public async Task<ActionResult<ChainHeatmapResponse>> GetHeatmap(
        [FromQuery] string underlying,
        [FromQuery] DateOnly? expiry,
        [FromQuery] DateOnly? day,
        [FromQuery] int? margin,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(underlying))
            return BadRequest(new { message = "underlying is required." });
        if (InFuture(day)) return BadRequest(new { message = "day is in the future; nothing has been recorded for it." });
        return Ok(await _reader.GetHeatmapAsync(underlying, expiry, day, margin ?? 10, cancellationToken));
    }

    /// <summary>
    /// The day's straddle band: spot at 09:30 IST plus or minus 1.62 times E, E being
    /// the 09:30 ATM straddle scaled to the rest of the day; on expiry day also the
    /// wider 1.97 band.
    /// </summary>
    [HttpGet("band")]
    public async Task<ActionResult<StraddleBandResponse>> GetBand(
        [FromQuery] string underlying,
        [FromQuery] DateOnly? day,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(underlying))
            return BadRequest(new { message = "underlying is required." });
        if (InFuture(day)) return BadRequest(new { message = "day is in the future; nothing has been recorded for it." });
        return Ok(await _reader.GetBandAsync(underlying, day, cancellationToken));
    }

    /// <summary>
    /// What the recorded chain of a day covers: the nearest expiry's captures against
    /// the session's minutes, every missing, thin or stalled stretch, and the minutes
    /// shown from the option history instead.
    /// </summary>
    [HttpGet("gaps")]
    public async Task<ActionResult<ChainGapsResponse>> GetGaps(
        [FromQuery] string underlying,
        [FromQuery] DateOnly? day,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(underlying))
            return BadRequest(new { message = "underlying is required." });
        if (InFuture(day)) return BadRequest(new { message = "day is in the future; nothing has been recorded for it." });
        return Ok(await _reader.GetGapsAsync(underlying, day, cancellationToken));
    }

    /// <summary>
    /// The flow chart's session: the index in candles of <paramref name="tf"/> minutes,
    /// each with the near-month future's volume and its z-score, the chain's open
    /// interest and volume weighted by delta, the change in its open interest, the
    /// walls, and the sample four-point score. Admins only while the score is untested.
    /// </summary>
    /// <param name="day">The IST session; omitted, today.</param>
    /// <param name="tf">1, 5 or 15 (default 5).</param>
    [HttpGet("flow")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<ActionResult<OptionFlowResponse>> GetFlow(
        [FromServices] OptionFlowReader flow,
        [FromQuery] string underlying,
        [FromQuery] DateOnly? day,
        [FromQuery] int? tf,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(underlying))
            return BadRequest(new { message = "underlying is required." });
        if (InFuture(day)) return BadRequest(new { message = "day is in the future; nothing has been recorded for it." });
        int timeframe = tf ?? 5;
        if (!OptionFlowMath.Timeframes.Contains(timeframe))
            return BadRequest(new { message = "tf must be 1, 5 or 15." });
        return Ok(await flow.GetAsync(underlying, day, timeframe, cancellationToken));
    }

    /// <summary>
    /// The volume profile page's sessions: the near-month future's one-minute bars
    /// over the last <paramref name="sessions"/> sessions up to
    /// <paramref name="day"/>, with each day's premium over the index. The page
    /// builds the profile from them. Admins only while it is a sample.
    /// </summary>
    /// <param name="day">The last IST session; omitted, today.</param>
    /// <param name="sessions">1 to 10 (default 6).</param>
    [HttpGet("volume-profile")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<ActionResult<VolumeProfileResponse>> GetVolumeProfile(
        [FromServices] VolumeProfileReader profile,
        [FromQuery] string underlying,
        [FromQuery] DateOnly? day,
        [FromQuery] int? sessions,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(underlying))
            return BadRequest(new { message = "underlying is required." });
        if (InFuture(day)) return BadRequest(new { message = "day is in the future; nothing has been recorded for it." });
        if (sessions is < 1 or > VolumeProfileMath.MaxSessions)
            return BadRequest(new { message = $"sessions must be 1 to {VolumeProfileMath.MaxSessions}." });
        return Ok(await profile.GetAsync(underlying, day, sessions, cancellationToken));
    }

    /// <summary>
    /// Support and resistance from volume (R1–R5 and S1–S5) and the thin gaps, for
    /// one moment and from the minutes closed by then only. For looking at: no script
    /// reads it, and it has not been tested as a rule. Admins only.
    /// </summary>
    /// <param name="day">The IST session; omitted, today.</param>
    /// <param name="symbol">The future to read; omitted, the nearest to expire that day.</param>
    /// <param name="at">An IST clock on the day ("11:00"); omitted, now, or the close of a day that is over.</param>
    /// <param name="mode">"fixed": the last <paramref name="candles"/> candles. "session": the day alone.</param>
    /// <param name="timeframe">Candle minutes: 1, 5 (default) or 15.</param>
    /// <param name="candles">30 to 1000 (default 360); only for "fixed".</param>
    [HttpGet("volume-zones")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<ActionResult<VolumeZonesResponse>> GetVolumeZones(
        [FromServices] VolumeProfileReader profile,
        [FromQuery] string underlying,
        [FromQuery] DateOnly? day,
        [FromQuery] string? symbol,
        [FromQuery] TimeOnly? at,
        [FromQuery] string mode = VolumeZones.Fixed,
        [FromQuery] int timeframe = 5,
        [FromQuery] int candles = VolumeZones.DefaultCandles,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(underlying)) return BadRequest(new { message = "underlying is required." });
        if (InFuture(day)) return BadRequest(new { message = "day is in the future; nothing has been recorded for it." });
        if (mode is not (VolumeZones.Fixed or VolumeZones.Session)) return BadRequest(new { message = "mode is fixed or session." });
        if (!VolumeZones.Timeframes.Contains(timeframe)) return BadRequest(new { message = $"timeframe is one of {string.Join(", ", VolumeZones.Timeframes)}." });
        if (candles is < VolumeZones.MinCandles or > VolumeZones.MaxCandles)
            return BadRequest(new { message = $"candles must be {VolumeZones.MinCandles} to {VolumeZones.MaxCandles}." });
        return Ok(await profile.GetZonesAsync(new(underlying, day, symbol, at, mode, timeframe, candles), cancellationToken));
    }

    /// <summary>How far the chain-minutes table has been filled, live and by the backfill.</summary>
    [HttpGet("metrics/status")]
    public ActionResult<ChainMetricsStatusResponse> GetStatus([FromServices] OptionChainMetricsState state)
        => Ok(new ChainMetricsStatusResponse
        {
            Enabled = state.Enabled,
            LastPassUtc = state.LastPassUtc,
            NewestCaptureUtc = state.NewestCaptureUtc,
            LiveRowsWritten = state.LiveRowsWritten,
            BackfillRowsWritten = state.BackfillRowsWritten,
            HistoryRowsWritten = state.HistoryRowsWritten,
            BackfillDaysQueued = state.BackfillDaysQueued,
            BackfillDaysDone = state.BackfillDaysDone,
            BackfillCurrent = state.BackfillCurrent,
            BackfillFinishedUtc = state.BackfillFinishedUtc,
            LastError = state.LastError,
            LastErrorUtc = state.LastErrorUtc,
        });

    private bool InFuture(DateOnly? day) => day is { } d && d > IstTime.DateOf(_time.GetUtcNow().UtcDateTime);
}
