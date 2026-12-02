using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.MarketData;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Services;

/// <summary>What one day's check of the live bar store found, and what it added.</summary>
/// <param name="State">
/// <see cref="LiveBarDayFill.Whole"/>, <see cref="LiveBarDayFill.Filled"/>,
/// <see cref="LiveBarDayFill.Short"/> or <see cref="LiveBarDayFill.Closed"/>.
/// </param>
/// <param name="Expected">The session's minutes up to the end checked.</param>
/// <param name="Before">Of those, the minutes the store held before the check.</param>
/// <param name="Added">Minutes added (in a dry run: the ones the stored candles would add).</param>
/// <param name="Missing">Minutes still missing afterwards.</param>
/// <param name="Source">Where the added bars came from (the candles' source), when any were added.</param>
public sealed record LiveBarDayResult(
    string Symbol,
    DateOnly Day,
    string State,
    int Expected,
    int Before,
    int Added,
    int Missing,
    string? Source,
    string Message);

/// <summary>
/// Checks one symbol's session in the live bar store (<c>live_bars</c>) and fills the
/// minutes it is missing from the stored 1-minute candles, asking the history vendors
/// (Dhan first, see <see cref="HistoryVendorOrder"/>) when the candle store lacks them too.
/// </summary>
/// <remarks>
/// The live runs read "yesterday" and "today's open" from this store. On 1 Dec 2026 the
/// desk was down all day (an AWS suspension) and the store had no 1 Dec at all, and
/// nothing said so: on 2 Dec V2, V2BE and V2OB read 30 Nov as yesterday. The morning job
/// now checks the previous trading day before the plan starts.
/// <para>
/// Only missing minutes are added; a recorded bar is never replaced. A filled bar has a
/// tick count of 0 (no tick made it) and the candle's source as its own. On the day
/// itself only minutes that ended more than a minute ago are filled, so the live writer
/// keeps the minute it is building.
/// </para>
/// </remarks>
public sealed class LiveBarDayFill(
    TradingDbContext db,
    IMarketDataService marketData,
    IMarketSessionService sessions,
    ILogger<LiveBarDayFill> logger)
{
    public const string Whole = "whole";
    public const string Filled = "filled";
    public const string Short = "short";
    public const string Closed = "closed";

    private const string CandleResolution = "1";
    private const string BarResolution = "1m";

    /// <param name="day">The IST trading day; the trading day before today's when null.</param>
    /// <param name="dryRun">Say what is missing and what the stored candles would add; write and ask nothing.</param>
    public async Task<LiveBarDayResult> FillAsync(
        string symbol,
        DateOnly? day,
        DateTime nowUtc,
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(symbol)) throw new ArgumentException("Symbol is required.", nameof(symbol));
        symbol = symbol.Trim();
        nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);

        var today = IstTime.DateOf(nowUtc);
        var checkedDay = day ?? PreviousTradingDay(symbol, today);
        if (checkedDay is not DateOnly d)
        {
            return new LiveBarDayResult(symbol, today, Closed, 0, 0, 0, 0, null,
                $"{symbol}: no trading day in the 10 days before {today:yyyy-MM-dd}.");
        }

        var (open, close, trading) = Session(symbol, d);
        if (!trading)
        {
            return new LiveBarDayResult(symbol, d, Closed, 0, 0, 0, 0, null, $"{symbol} {d:yyyy-MM-dd}: not a trading day.");
        }

        // Minutes that ended more than a minute ago: the live writer keeps the one it is building.
        var lastStart = new DateTime(nowUtc.Ticks - nowUtc.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc).AddMinutes(-1);
        var end = close < lastStart ? close : lastStart;
        var expected = new List<DateTime>();
        for (var m = open; m < end; m = m.AddMinutes(1)) expected.Add(m);
        if (expected.Count == 0)
        {
            return new LiveBarDayResult(symbol, d, Whole, 0, 0, 0, 0, null, $"{symbol} {d:yyyy-MM-dd}: the session has not started.");
        }

        var have = (await db.LiveBars.AsNoTracking()
                .Where(x => x.Symbol == symbol && x.Resolution == BarResolution && x.BarStartUtc >= open && x.BarStartUtc < end)
                .Select(x => x.BarStartUtc)
                .ToListAsync(cancellationToken))
            .Select(Utc)
            .ToHashSet();
        var missing = expected.Where(m => !have.Contains(m)).ToList();
        int before = expected.Count - missing.Count;
        if (missing.Count == 0)
        {
            return new LiveBarDayResult(symbol, d, Whole, expected.Count, before, 0, 0, null,
                $"{symbol} {d:yyyy-MM-dd}: all {expected.Count} minutes are in the live bar store.");
        }

        var candles = await StoredCandlesAsync(symbol, open, end, cancellationToken);
        string? refusal = null;
        if (!dryRun && missing.Any(m => !candles.ContainsKey(m)))
        {
            try
            {
                await marketData.SyncHistoryAsync(new SyncHistoryRequest
                {
                    Symbol = symbol,
                    Resolution = CandleResolution,
                    FromDate = d,
                    ToDate = d,
                }, cancellationToken);
                candles = await StoredCandlesAsync(symbol, open, end, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                refusal = ex.Message;
                logger.LogWarning(ex, "Live bar fill for {Symbol} {Day}: the history vendors could not serve the day.", symbol, d);
            }
        }

        var added = missing.Where(candles.ContainsKey).Select(m => candles[m]).ToList();
        if (!dryRun && added.Count > 0)
        {
            db.LiveBars.AddRange(added.Select(c => new LiveBar
            {
                Symbol = symbol,
                Resolution = BarResolution,
                BarStartUtc = Utc(c.TimeStampUtc),
                Open = c.Open,
                High = c.High,
                Low = c.Low,
                Close = c.Close,
                VolumeDelta = c.Volume,
                TickCount = 0,
                UpdatedUtc = nowUtc,
                SourceKey = c.SourceKey,
            }));
            await db.SaveChangesAsync(cancellationToken);
        }

        int still = missing.Count - added.Count;
        string? source = added.Count == 0 ? null : string.Join("+", added.Select(c => c.SourceKey).Distinct().Order());
        string state = still == 0 ? Filled : Short;
        string verb = dryRun ? "would add" : "added";
        string message = $"{symbol} {d:yyyy-MM-dd}: {before} of {expected.Count} minutes were in the live bar store; "
            + (added.Count > 0 ? $"{verb} {added.Count} from the stored {source} candles" : "no candles to add them from")
            + (still > 0 ? $"; {still} still missing" : string.Empty)
            + (refusal is null ? "." : $" (the history vendors: {refusal}).");
        if (!dryRun)
        {
            logger.LogInformation("Live bar fill: {Message}", message);
        }

        return new LiveBarDayResult(symbol, d, state, expected.Count, before, added.Count, still, source, message);
    }

    /// <summary>The trading day before <paramref name="day"/> on the symbol's exchange, within 10 days.</summary>
    public DateOnly? PreviousTradingDay(string symbol, DateOnly day)
    {
        for (var d = day.AddDays(-1); d >= day.AddDays(-10); d = d.AddDays(-1))
        {
            if (Session(symbol, d).Trading) return d;
        }

        return null;
    }

    /// <summary>The 1-minute candles stored for the window, one per minute.</summary>
    private async Task<Dictionary<DateTime, Candle>> StoredCandlesAsync(string symbol, DateTime from, DateTime to, CancellationToken cancellationToken)
    {
        var rows = await db.Candles.AsNoTracking()
            .Where(x => x.Symbol == symbol && x.Resolution == CandleResolution && x.TimeStampUtc >= from && x.TimeStampUtc < to)
            .ToListAsync(cancellationToken);
        return rows
            .GroupBy(x => Utc(x.TimeStampUtc))
            .ToDictionary(g => g.Key, g => g.First());
    }

    /// <summary>
    /// The symbol's session that day: BSE's for a BSE symbol, MCX's for an MCX one, NSE's
    /// otherwise, in the symbol's own segment (an index or a share: the cash market's).
    /// </summary>
    private (DateTime Open, DateTime Close, bool Trading) Session(string symbol, DateOnly day)
    {
        int colon = symbol.IndexOf(':');
        string exchange = colon > 0 ? symbol[..colon].ToUpperInvariant() : "NSE";
        var info = exchange switch
        {
            "MCX" => sessions.GetSessionInfo(IstTime.MiddayUtc(day), "MCX", "COM"),
            "BSE" => sessions.GetSessionInfo(IstTime.MiddayUtc(day), "BSE", EquityMarketHours.SegmentOf(symbol)),
            _ => sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", EquityMarketHours.SegmentOf(symbol)),
        };
        return (Utc(info.SessionOpenUtc), Utc(info.SessionCloseUtc), info.IsTradingDay);
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
