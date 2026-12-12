using AlgoTrading.Application.UseCases.MarketData;
using AlgoTrading.Contracts.MarketData;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// Exposes endpoints to sync historical OHLCV data directly from the broker into the local database, 
/// and to query the locally cached history.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class MarketDataController : ControllerBase
{
    private readonly SyncHistoryUseCase _syncHistoryUseCase;
    private readonly GetStoredCandlesUseCase _getStoredCandlesUseCase;
    private readonly TradingDbContext _dbContext;
    private readonly IMemoryCache _cache;

    public MarketDataController(
        SyncHistoryUseCase syncHistoryUseCase,
        GetStoredCandlesUseCase getStoredCandlesUseCase,
        TradingDbContext dbContext,
        IMemoryCache cache)
    {
        _syncHistoryUseCase = syncHistoryUseCase;
        _getStoredCandlesUseCase = getStoredCandlesUseCase;
        _dbContext = dbContext;
        _cache = cache;
    }

    /// <summary>
    /// How long the inventory is reused. Five pages poll it every minute; the
    /// stored candles' part is a read of candle_coverage, but the live part still
    /// groups live_bars, so the answer is shared for a minute rather than read
    /// per caller.
    /// </summary>
    private static readonly TimeSpan CoverageFor = TimeSpan.FromSeconds(60);
    private const string CoverageKey = "market-data:coverage";

    /// <summary>
    /// The data inventory: every (symbol, resolution) this installation has
    /// candles for, with the exact date range and bar count — so a user can see
    /// at a glance what is chartable before picking anything.
    /// Sources: "backfill" = the candles table (broker history, the importers and
    /// the nightly archive), "live" = 1-minute bars aggregated during live
    /// ingestion sessions.
    /// </summary>
    /// <remarks>
    /// The candles' figures come from candle_coverage, which
    /// <see cref="AlgoTrading.Api.Services.CandleCoverageService"/> keeps: a pair whose candles
    /// changed is recounted within a minute or two, and every pair every night.
    /// Until 12 Dec 2026 they were a GROUP BY over every candle on each request,
    /// which passed the 30-second command timeout at about 95 million rows
    /// (incident #623). Before the first full count has finished (just after the
    /// deploy that added it, at the next quiet hour) the answer is 503 with a
    /// message, never a partial list read as the whole inventory.
    /// </remarks>
    [HttpGet("coverage")]
    public async Task<IActionResult> GetCoverage(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CoverageKey, out object? cached) && cached is not null)
            return Ok(cached);

        var counted = await CandleCoverageStore.ReadAsync(_dbContext, cancellationToken);
        if (counted is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "The stored candles are being counted for the first time. The count runs at quiet hours "
                    + "(01:00–08:30 IST on a weekday, any time at the weekend) and takes a few minutes; this list is "
                    + "served from then on.",
            });
        }

        var backfill = counted
            .Select(c => new
            {
                symbol = c.Symbol,
                resolution = c.Resolution,
                fromUtc = c.FirstUtc,
                toUtc = c.LastUtc,
                barCount = c.BarCount,
                source = "backfill",
            })
            .ToList();

        var live = await _dbContext.LiveBars
            .AsNoTracking()
            .GroupBy(b => new { b.Symbol, b.Resolution })
            .Select(g => new
            {
                symbol = g.Key.Symbol,
                resolution = g.Key.Resolution,
                fromUtc = g.Min(x => x.BarStartUtc),
                toUtc = g.Max(x => x.BarStartUtc),
                barCount = g.LongCount(),
                source = "live",
            })
            .ToListAsync(cancellationToken);

        var rows = backfill.Concat(live)
            .OrderBy(r => r.symbol)
            .ThenBy(r => r.source)
            .ThenBy(r => r.resolution)
            .ToList();

        _cache.Set(CoverageKey, rows, CoverageFor);
        return Ok(rows);
    }

    /// <summary>
    /// Pulls candles from the broker's history API into the local store. Each
    /// call spends the desk's per-app broker limits, which the live desk shares,
    /// so only the engine's Service account (the backtest feed,
    /// core/api_client.py) and an admin may call it.
    /// </summary>
    [HttpPost("history/sync")]
    [Authorize(Roles = LiveDataController.Writers)]
    public async Task<IActionResult> SyncHistory(
        [FromBody] SyncHistoryRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Symbol))
        {
            return BadRequest(new { message = "Symbol is required." });
        }

        try
        {
            var result = await _syncHistoryUseCase.ExecuteAsync(request, cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            // Broker-side refusals (no session, FYERS "Invalid symbol" for an
            // expired contract) are facts about the request, not server faults:
            // answer 400 with the reason so callers can branch on it instead of
            // parsing a stack trace.
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("history/local")]
    public async Task<IActionResult> GetStoredHistory(
        [FromQuery] GetStoredCandlesRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Symbol))
        {
            return BadRequest(new { message = "Symbol is required" });
        }

        var result = await _getStoredCandlesUseCase.ExecuteAsync(request, cancellationToken);
        return Ok(result);
    }
}
