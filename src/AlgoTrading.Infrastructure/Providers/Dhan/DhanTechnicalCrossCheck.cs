using System.Globalization;
using System.Net;
using System.Text;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.MarketData;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Patterns;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

// The daily cross-check: after the close, the desk's own SMA 20, EMA 20 and 50, RSI 14
// and MACD histogram, computed by the strategies' formulas (IndicatorMath, the C# port of
// strategies/indicators.py) on the platform's candles, held against Dhan's Technical
// Data for the same symbols on daily and 5-minute candles. A value outside its tolerance
// raises one alert for the day.

/// <summary>One candle as the cross-check needs it: when it started and where it closed.</summary>
public readonly record struct DhanCheckCandle(DateTime StartUtc, double Close);

/// <summary>How far the desk's value may be from Dhan's and still agree, and why.</summary>
/// <remarks>
/// <para>
/// Two things make honest values differ, and the tolerances are set by them.
/// </para>
/// <para>
/// <b>Warm-up.</b> An EMA, Wilder's RSI and the MACD remember every candle they have
/// read, so they depend a little on where the history starts; an SMA does not. The desk
/// reads at least <see cref="MinCandles"/> candles (about 270 sessions of daily ones,
/// about 14 of 5-minute ones), and Dhan's history is its own length. After 200 candles
/// past its seed a 50-candle EMA keeps 0.03% of the seed's error, Wilder's RSI under
/// 1e-6 of a point. On 3 Dec 2026, on Dhan's own daily candles for RELIANCE and NIFTY
/// BANK, the desk's SMA 20, EMA 20, RSI 14 and MACD histogram agreed with Dhan's to
/// Dhan's own precision (about seven significant digits) and the EMA 50 was within
/// 0.001%; only the EMA 200 (not compared) was 1.3% away, because Dhan seeds it on a
/// shorter history.
/// </para>
/// <para>
/// <b>The candles.</b> The desk's 5-minute candles of the day are built from its own
/// live ticks; Dhan's from the exchange's. A candle's last trade can differ by a tick
/// or two. On NIFTY 50's 5-minute candles of 2 Dec 2026 (the desk's live bars against
/// Dhan's values) that moved the SMA 20 by 0.0024%, the EMAs by up to 0.004%, the MACD
/// histogram by 0.0009% of the price, and the RSI by 1.0 point: RSI is the one that
/// feels the last candles most.
/// </para>
/// <para>
/// So: the averages within <see cref="AverageShare"/> (0.05%) of the price, ten times
/// the worst seen and still under a 5-minute candle's usual move; the MACD histogram
/// within <see cref="MacdShare"/> (0.02%) of the price, its own scale being near zero;
/// RSI within <see cref="RsiDailyPoints"/> point on daily candles and
/// <see cref="RsiIntradayPoints"/> on intraday ones. A different formula (Cutler's RSI
/// for Wilder's, a 21 for a 20, a candle read twice or skipped) lands well outside.
/// </para>
/// <para>
/// The SMA 20 is the anchor: having no warm-up, it disagrees only when the candles do.
/// </para>
/// </remarks>
public static class DhanTechnicalTolerance
{
    /// <summary>What is compared, by Dhan's identifiers.</summary>
    public static readonly IReadOnlyList<string> Indicators = ["SMA_20", "EMA_20", "EMA_50", "RSI_14", "MACD_HIST"];

    /// <summary>The indicator with no warm-up: a disagreement there is a disagreement about the candles.</summary>
    public const string Anchor = "SMA_20";

    /// <summary>SMA and EMA: 0.05% of the price.</summary>
    public const double AverageShare = 0.0005;

    /// <summary>MACD histogram: 0.02% of the price.</summary>
    public const double MacdShare = 0.0002;

    public const double RsiDailyPoints = 1.0;

    public const double RsiIntradayPoints = 3.0;

    /// <summary>Fewer candles than this and nothing is compared: the EMA 50 and the MACD would still carry their seeds.</summary>
    public const int MinCandles = 250;

    /// <summary>
    /// Dhan's values may be this many candles behind the desk's latest. Dhan's answer names
    /// no candle, and late on 3 Dec 2026 its daily values were still on 1 Dec.
    /// </summary>
    public const int MaxLag = 2;

    /// <summary>The largest difference that agrees, in the indicator's unit, at <paramref name="price"/>.</summary>
    public static double For(string indicator, string timeframe, double price) => indicator switch
    {
        "RSI_14" => DhanTechnicalTimeframe.IsIntraday(timeframe) ? RsiIntradayPoints : RsiDailyPoints,
        "MACD_HIST" => MacdShare * Math.Abs(price),
        _ => AverageShare * Math.Abs(price),
    };
}

/// <summary>One indicator held against Dhan's.</summary>
public sealed record DhanIndicatorComparison(string Indicator, double? Ours, double? Dhan, double? Tolerance)
{
    public double? Difference => Ours is double o && Dhan is double d ? o - d : null;

    /// <summary>Null when one side has no value.</summary>
    public bool? Within => Difference is double diff && Tolerance is double t ? Math.Abs(diff) <= t : null;
}

/// <summary>One symbol on one candle length: the verdict, the candle it was judged on, and each indicator.</summary>
public sealed record DhanTechnicalComparisonResult(string Status, int? Lag, DateTime? CandleUtc, IReadOnlyList<DhanIndicatorComparison> Indicators, string Note);

/// <summary>The comparison itself. Pure, so every verdict is a test.</summary>
public static class DhanTechnicalComparison
{
    public const string Ok = "ok";

    /// <summary>The candles agree (the SMA does), an indicator does not.</summary>
    public const string Mismatch = "mismatch";

    /// <summary>The SMA 20 disagrees on every candle tried: the two sides' candles are not the same.</summary>
    public const string Candles = "candles";

    public const string Skipped = "skipped";

    /// <summary>Not compared; Dhan's values are kept for the record.</summary>
    public static DhanTechnicalComparisonResult Skip(IReadOnlyDictionary<string, double> dhan, string why) => new(
        Skipped, null, null,
        DhanTechnicalTolerance.Indicators.Select(id => new DhanIndicatorComparison(id, null, dhan.TryGetValue(id, out var d) ? d : null, null)).ToList(),
        why);

    /// <summary>
    /// The desk's values on each of its last <see cref="DhanTechnicalTolerance.MaxLag"/> + 1
    /// candles; of those whose SMA 20 agrees with Dhan's, the one closest to Dhan's over all
    /// five (the sum of each difference over its tolerance, the later candle winning a tie)
    /// is taken as the candle Dhan's values are "as of", and judged there.
    /// </summary>
    /// <param name="candles">Oldest first, closed candles only.</param>
    public static DhanTechnicalComparisonResult Compare(IReadOnlyList<DhanCheckCandle> candles, IReadOnlyDictionary<string, double> dhan, string timeframe)
    {
        if (!DhanTechnicalTolerance.Indicators.Any(dhan.ContainsKey)) return Skip(dhan, "Dhan sent none of the compared indicators.");
        if (candles.Count < DhanTechnicalTolerance.MinCandles)
            return Skip(dhan, $"Only {candles.Count} candles; the EMAs and the MACD need {DhanTechnicalTolerance.MinCandles} to settle.");

        var closes = candles.Select(c => c.Close).ToList();
        var series = new Dictionary<string, double?[]>(StringComparer.Ordinal)
        {
            ["SMA_20"] = IndicatorMath.Sma(closes, 20),
            ["EMA_20"] = IndicatorMath.Ema(closes, 20),
            ["EMA_50"] = IndicatorMath.Ema(closes, 50),
            ["RSI_14"] = IndicatorMath.Rsi(closes, 14),
            ["MACD_HIST"] = IndicatorMath.MacdHistogram(closes),
        };

        List<DhanIndicatorComparison> At(int index) => DhanTechnicalTolerance.Indicators
            .Select(id => new DhanIndicatorComparison(id, series[id][index], dhan.TryGetValue(id, out var d) ? d : null,
                DhanTechnicalTolerance.For(id, timeframe, closes[index])))
            .ToList();

        static double Score(IEnumerable<DhanIndicatorComparison> rows) =>
            rows.Where(r => r.Difference is not null).Sum(r => Math.Abs(r.Difference!.Value) / Math.Max(r.Tolerance!.Value, 1e-12));
        static DhanIndicatorComparison AnchorOf(IEnumerable<DhanIndicatorComparison> rows) =>
            rows.Single(r => r.Indicator == DhanTechnicalTolerance.Anchor);

        // The SMA, having no warm-up, says which candles can be Dhan's; the closest of those is.
        int last = candles.Count - 1;
        var tried = Enumerable.Range(0, DhanTechnicalTolerance.MaxLag + 1).Select(k => (Lag: k, Rows: At(last - k))).ToList();
        var candidates = tried.Where(t => AnchorOf(t.Rows).Within != false).ToList();
        var (lag, best) = (candidates.Count > 0 ? candidates : tried).MinBy(t => Score(t.Rows));

        var anchor = AnchorOf(best);
        string status = anchor.Within == false ? Candles
            : best.Any(r => r.Within == false) ? Mismatch
            : Ok;

        string note = status == Candles
            ? $"The SMA 20 disagrees on each of the desk's last {DhanTechnicalTolerance.MaxLag + 1} candles: the two sides' candles are not the same (a missing or extra candle, a corporate action, a stale side)."
            : lag > 0 ? $"Dhan's values are {lag} candle(s) behind the desk's latest."
            : string.Empty;
        return new DhanTechnicalComparisonResult(status, lag, candles[last - lag].StartUtc, best, note);
    }
}

/// <summary>The candles for one comparison, where they came from, and why there are none when there are none.</summary>
/// <param name="Problem">Set when the comparison cannot be made (no candle at the session's last slot): the row is skipped with this.</param>
/// <param name="Note">Worth recording but not a reason to skip, e.g. a history sync that failed.</param>
public sealed record DhanCheckCandles(IReadOnlyList<DhanCheckCandle> Candles, string Source, string? Problem, string? Note);

/// <summary>
/// The platform's candles for a cross-check, read the way a strategy's warm-up reads
/// them: the candle store first, and the platform's history sync (Dhan first, then
/// FYERS) when the store is short.
/// </summary>
/// <remarks>
/// The day's own 5-minute candles reach the store only with the 23:50 archive, so for
/// the day being checked they come from the store if it already has them, else from the
/// desk's live 1-minute bars rolled up exactly as the indicator alerts roll them
/// (<see cref="SessionBarAggregator"/>), else from the history sync. A day whose last
/// 5-minute candle (15:25) none of those has is skipped, not called a mismatch: on
/// 3 Dec 2026 Dhan's history still lacked all of 2 Dec at 01:00, while its Technical
/// Data was already on 2 Dec's last candle.
/// </remarks>
public sealed class DhanTechnicalCandles
{
    /// <summary>Calendar days of daily candles read: about 270 sessions.</summary>
    public const int DailyLookbackDays = 400;

    /// <summary>Calendar days of intraday candles read: about 14 sessions, over 1,000 five-minute candles.</summary>
    public const int IntradayLookbackDays = 20;

    /// <summary>The source named for a day built from the live 1-minute bars.</summary>
    public const string LiveBarsSource = "live-bars";

    private readonly TradingDbContext _db;
    private readonly IMarketDataService _marketData;
    private readonly IMarketSessionService _sessions;
    private readonly ILogger<DhanTechnicalCandles> _logger;

    public DhanTechnicalCandles(TradingDbContext db, IMarketDataService marketData, IMarketSessionService sessions, ILogger<DhanTechnicalCandles> logger)
    {
        _db = db;
        _marketData = marketData;
        _sessions = sessions;
        _logger = logger;
    }

    public Task<DhanCheckCandles> LoadAsync(string symbol, string timeframe, DateOnly day, DateTime nowUtc, CancellationToken cancellationToken = default) =>
        timeframe == DhanTechnicalTimeframe.Daily
            ? DailyAsync(symbol, day, cancellationToken)
            : IntradayAsync(symbol, int.Parse(timeframe, CultureInfo.InvariantCulture), day, nowUtc, cancellationToken);

    private async Task<DhanCheckCandles> DailyAsync(string symbol, DateOnly day, CancellationToken cancellationToken)
    {
        var from = day.AddDays(-DailyLookbackDays);
        DateTime fromUtc = IstTime.StartOfDayUtc(from), toUtc = IstTime.StartOfDayUtc(day.AddDays(1));
        var stored = await StoreAsync(symbol, ResolutionCodes.Daily, fromUtc, toUtc, cancellationToken);

        string? note = null;
        // The day's own candle may simply not be published yet; the comparison finds which day Dhan's values are on.
        if (stored.Count < DhanTechnicalTolerance.MinCandles || !stored.Any(c => IstTime.DateOf(c.Candle.StartUtc) == day))
        {
            note = await SyncAsync(symbol, ResolutionCodes.Daily, from, day, cancellationToken);
            stored = await StoreAsync(symbol, ResolutionCodes.Daily, fromUtc, toUtc, cancellationToken);
        }

        return new DhanCheckCandles(stored.Select(c => c.Candle).ToList(), Sources(stored, null), null, note);
    }

    private async Task<DhanCheckCandles> IntradayAsync(string symbol, int minutes, DateOnly day, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var session = _sessions.GetSessionInfo(IstTime.MiddayUtc(day), Exchange(symbol), "CM");
        if (!session.IsTradingDay)
            return new DhanCheckCandles([], string.Empty, $"{day.ToString("d MMM yyyy", CultureInfo.InvariantCulture)} was not a trading day.", null);

        var window = new SessionWindow(session.SessionOpenUtc, session.SessionCloseUtc);
        var lastStart = LastCandleStart(window, minutes);
        string resolution = minutes.ToString(CultureInfo.InvariantCulture);
        var from = day.AddDays(-IntradayLookbackDays);
        DateTime fromUtc = IstTime.StartOfDayUtc(from), dayUtc = IstTime.StartOfDayUtc(day);

        var stored = await StoreAsync(symbol, resolution, fromUtc, window.CloseUtc, cancellationToken);
        var history = stored.Where(c => c.Candle.StartUtc < dayUtc).ToList();
        var dayCandles = stored.Where(c => c.Candle.StartUtc >= window.OpenUtc).Select(c => c.Candle).ToList();
        string? daySource = null;

        if (!Has(dayCandles, lastStart))
        {
            var live = await LiveDayAsync(symbol, window, minutes, nowUtc, cancellationToken);
            if (Has(live, lastStart))
            {
                dayCandles = live;
                daySource = LiveBarsSource;
            }
        }

        // A trading day missing from the store (the desk down that day) would bend the EMAs
        // as surely as a wrong formula, so it is filled before anything is compared.
        var tradingDays = TradingDays(Exchange(symbol), from, day).ToList();
        List<DateOnly> Missing() =>
            tradingDays.Except(history.Select(c => IstTime.DateOf(c.Candle.StartUtc))).ToList();

        string? note = null;
        if (Missing().Count > 0 || history.Count < DhanTechnicalTolerance.MinCandles || !Has(dayCandles, lastStart))
        {
            note = await SyncAsync(symbol, resolution, from, day, cancellationToken);
            stored = await StoreAsync(symbol, resolution, fromUtc, window.CloseUtc, cancellationToken);
            history = stored.Where(c => c.Candle.StartUtc < dayUtc).ToList();
            if (!Has(dayCandles, lastStart))
            {
                dayCandles = stored.Where(c => c.Candle.StartUtc >= window.OpenUtc).Select(c => c.Candle).ToList();
                daySource = null;
            }

            if (Missing() is { Count: > 0 } missing)
            {
                string days = string.Join(", ", missing.Select(d => d.ToString("d MMM", CultureInfo.InvariantCulture)));
                note = string.Join(" ", new[] { note, $"No {minutes}-minute candles in the store for {days}, even after the history sync." }.Where(n => n is not null));
            }
        }

        if (!Has(dayCandles, lastStart))
        {
            return new DhanCheckCandles([], Sources(history, null),
                string.Create(CultureInfo.InvariantCulture,
                    $"No {minutes}-minute candle at {IstTime.ToIst(lastStart):HH:mm} IST on {day:d MMM}: not in the candle store, the live bars or the history vendors yet."), note);
        }

        var candles = history.Select(c => c.Candle)
            .Concat(dayCandles)
            .GroupBy(c => c.StartUtc).Select(g => g.Last())
            .OrderBy(c => c.StartUtc)
            .ToList();
        var sources = daySource is null ? stored : history;
        return new DhanCheckCandles(candles, Sources(sources, daySource), null, note);
    }

    /// <summary>The start of a session's last candle of <paramref name="minutes"/>: 15:25 for 5 minutes on a 09:15–15:30 day.</summary>
    public static DateTime LastCandleStart(SessionWindow window, int minutes)
    {
        long span = TimeSpan.FromMinutes(minutes).Ticks;
        long count = ((window.CloseUtc - window.OpenUtc).Ticks + span - 1) / span;
        return window.OpenUtc.AddTicks(span * (count - 1));
    }

    private static bool Has(IEnumerable<DhanCheckCandle> candles, DateTime start) => candles.Any(c => c.StartUtc == start);

    /// <summary>The exchange's trading days from <paramref name="from"/> up to, not including, <paramref name="before"/>.</summary>
    private IEnumerable<DateOnly> TradingDays(string exchange, DateOnly from, DateOnly before)
    {
        for (var d = from; d < before; d = d.AddDays(1))
        {
            if (_sessions.GetSessionInfo(IstTime.MiddayUtc(d), exchange, "CM").IsTradingDay) yield return d;
        }
    }

    private static string Exchange(string symbol) => symbol.Split(':', 2)[0];

    private sealed record StoredCandle(DhanCheckCandle Candle, string Source);

    private async Task<List<StoredCandle>> StoreAsync(string symbol, string resolution, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken)
    {
        var rows = await _db.Candles.AsNoTracking()
            .Where(c => c.Symbol == symbol && c.Resolution == resolution && c.TimeStampUtc >= fromUtc && c.TimeStampUtc < beforeUtc)
            .OrderBy(c => c.TimeStampUtc)
            .Select(c => new { c.TimeStampUtc, c.Close, c.SourceKey })
            .ToListAsync(cancellationToken);
        return rows.Select(r => new StoredCandle(new DhanCheckCandle(DateTime.SpecifyKind(r.TimeStampUtc, DateTimeKind.Utc), (double)r.Close), r.SourceKey)).ToList();
    }

    /// <summary>The day's candles from the desk's live 1-minute bars, closed ones only.</summary>
    private async Task<List<DhanCheckCandle>> LiveDayAsync(string symbol, SessionWindow window, int minutes, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var rows = await _db.LiveBars.AsNoTracking()
            .Where(b => b.Resolution == ResolutionCodes.LiveBarResolution && b.Symbol == symbol && b.BarStartUtc >= window.OpenUtc && b.BarStartUtc < window.CloseUtc)
            .Select(b => new { b.BarStartUtc, b.Open, b.High, b.Low, b.Close })
            .ToListAsync(cancellationToken);
        var bars = rows.Select(r => new MinuteBar(DateTime.SpecifyKind(r.BarStartUtc, DateTimeKind.Utc), r.Open, r.High, r.Low, r.Close));
        return SessionBarAggregator.Aggregate(bars, window, minutes, nowUtc)
            .Where(b => b.IsClosed)
            .Select(b => new DhanCheckCandle(b.StartUtc, (double)b.Close))
            .ToList();
    }

    /// <summary>The platform's history sync for the window; a refusal is the note, not a failure of the check.</summary>
    private async Task<string?> SyncAsync(string symbol, string resolution, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        try
        {
            await _marketData.SyncHistoryAsync(new SyncHistoryRequest { Symbol = symbol, Resolution = resolution, FromDate = from, ToDate = to }, cancellationToken);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Indicator cross-check: the history sync of {Symbol} ({Resolution}) failed: {Message}", symbol, resolution, ex.Message);
            return $"History sync failed: {ex.Message}";
        }
    }

    private static string Sources(IEnumerable<StoredCandle> stored, string? daySource)
    {
        var names = stored.Select(c => string.IsNullOrWhiteSpace(c.Source) ? "unknown" : c.Source).ToHashSet(StringComparer.Ordinal);
        if (daySource is not null) names.Add(daySource);
        string text = string.Join("+", names.Order(StringComparer.Ordinal));
        return text.Length > 64 ? text[..64] : text;
    }
}

/// <summary>One day's check: every row stored, and the alert to send, if any.</summary>
public sealed record DhanTechnicalCheckReport(DateOnly Day, IReadOnlyList<DhanTechnicalCheck> Rows)
{
    /// <summary>Each symbol and candle length with its verdict.</summary>
    public IReadOnlyList<(string Symbol, string Timeframe, string Status)> Pairs =>
        Rows.GroupBy(r => (r.Symbol, r.Timeframe)).Select(g => (g.Key.Symbol, g.Key.Timeframe, g.First().Status)).ToList();

    public int Count(string status) => Pairs.Count(p => p.Status == status);

    /// <summary>The alert's text, or null when nothing compared was outside its tolerance.</summary>
    public string? AlertText => DhanTechnicalCheckText.Alert(this);
}

/// <summary>
/// Runs the cross-check for a day over <see cref="DhanTechnicalSettings.CrossCheckSymbols"/>,
/// on daily and 5-minute candles, and stores every comparison in <c>dhan_technical_checks</c>.
/// </summary>
public sealed class DhanTechnicalCrossCheck
{
    public static readonly IReadOnlyList<string> Timeframes = [DhanTechnicalTimeframe.Daily, DhanTechnicalTimeframe.FiveMinutes];

    private readonly DhanTechnicalReader _reader;
    private readonly DhanTechnicalCandles _candles;
    private readonly TradingDbContext _db;
    private readonly IOptionsMonitor<DhanSettings> _settings;

    public DhanTechnicalCrossCheck(DhanTechnicalReader reader, DhanTechnicalCandles candles, TradingDbContext db, IOptionsMonitor<DhanSettings> settings)
    {
        _reader = reader;
        _candles = candles;
        _db = db;
        _settings = settings;
    }

    /// <summary>Whether <paramref name="day"/> was checked already (the scheduled run checks a day once).</summary>
    public Task<bool> DoneAsync(DateOnly day, CancellationToken cancellationToken = default) =>
        _db.DhanTechnicalChecks.AsNoTracking().AnyAsync(c => c.CheckDay == day, cancellationToken);

    /// <summary>
    /// Checks <paramref name="day"/> and stores it, replacing what that day had. A symbol or
    /// candle length that cannot be compared is stored as skipped with why; a dead Dhan token
    /// or a lapsed plan stops the whole run, since nothing else would answer either.
    /// </summary>
    public async Task<DhanTechnicalCheckReport> RunAsync(DateOnly day, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var rows = new List<DhanTechnicalCheck>();
        var none = new Dictionary<string, double>();
        foreach (var text in _settings.CurrentValue.Technical.CrossCheckSymbolList)
        {
            DhanTechnicalSymbol symbol;
            try
            {
                symbol = await _reader.ResolveAsync(text, cancellationToken);
            }
            catch (DhanTechnicalSymbolException ex)
            {
                foreach (var tf in Timeframes) rows.AddRange(Rows(day, nowUtc, text, tf, DhanTechnicalComparison.Skip(none, ex.Message), null));
                continue;
            }

            foreach (var tf in Timeframes)
            {
                Dictionary<string, double> dhan;
                try
                {
                    var lookup = await _reader.GetAsync(symbol, tf, cancellationToken);
                    dhan = lookup.Answer.Values.GroupBy(v => v.Id).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
                }
                catch (DhanApiException ex) when (ex.StopsEverything)
                {
                    throw;
                }
                catch (Exception ex) when (ex is DhanApiException or DhanTechnicalBudgetException or HttpRequestException
                                           || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    rows.AddRange(Rows(day, nowUtc, symbol.Symbol, tf, DhanTechnicalComparison.Skip(none, $"Dhan did not answer: {ex.Message}"), null));
                    continue;
                }

                var loaded = await _candles.LoadAsync(symbol.Symbol, tf, day, nowUtc, cancellationToken);
                var result = loaded.Problem is { } problem
                    ? DhanTechnicalComparison.Skip(dhan, problem)
                    : DhanTechnicalComparison.Compare(loaded.Candles, dhan, tf);
                rows.AddRange(Rows(day, nowUtc, symbol.Symbol, tf, result, loaded));
            }
        }

        // Two saves, not one: the day's old rows must be gone before rows with the same keys arrive.
        var old = await _db.DhanTechnicalChecks.Where(c => c.CheckDay == day).ToListAsync(cancellationToken);
        if (old.Count > 0)
        {
            _db.DhanTechnicalChecks.RemoveRange(old);
            await _db.SaveChangesAsync(cancellationToken);
        }

        _db.DhanTechnicalChecks.AddRange(rows);
        await _db.SaveChangesAsync(cancellationToken);
        _db.ChangeTracker.Clear();
        return new DhanTechnicalCheckReport(day, rows);
    }

    private static IEnumerable<DhanTechnicalCheck> Rows(DateOnly day, DateTime nowUtc, string symbol, string timeframe, DhanTechnicalComparisonResult result, DhanCheckCandles? candles)
    {
        string note = string.Join(" ", new[] { result.Note, candles?.Note }.Where(n => !string.IsNullOrWhiteSpace(n)));
        return result.Indicators.Select(i => new DhanTechnicalCheck
        {
            CheckDay = day,
            CheckedUtc = nowUtc,
            Symbol = Cut(symbol, 64),
            Timeframe = timeframe,
            Indicator = i.Indicator,
            Ours = i.Ours,
            Dhan = i.Dhan,
            Difference = i.Difference,
            Tolerance = i.Tolerance,
            Within = i.Within,
            Status = result.Status,
            Lag = result.Lag,
            CandleUtc = result.CandleUtc,
            CandlesRead = candles?.Candles.Count ?? 0,
            CandleSource = candles?.Source ?? string.Empty,
            Note = Cut(note, 400),
        });
    }

    private static string Cut(string text, int max) => text.Length > max ? text[..max] : text;
}

/// <summary>When the scheduled cross-check runs, and which day a run asked for by hand checks. Pure.</summary>
public static class DhanTechnicalSchedule
{
    /// <summary>
    /// How long after the derivatives close a day is checked at the earliest: the last
    /// candles settled on both sides. It also moves a special evening session's check
    /// (Muhurat trading) past that session.
    /// </summary>
    public static readonly TimeSpan AfterClose = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Due on an NSE trading day from <paramref name="runAtIst"/> (16:30), and never sooner
    /// than <see cref="AfterClose"/> after that day's derivatives close, until midnight.
    /// </summary>
    public static bool Due(DateTime nowUtc, TimeSpan runAtIst, bool isTradingDay, DateTime closeUtc) =>
        isTradingDay && IstTime.ToIst(nowUtc).TimeOfDay >= runAtIst && nowUtc >= closeUtc + AfterClose;

    /// <summary>True from the open until <see cref="AfterClose"/> after the close: Dhan's intraday values are still moving.</summary>
    public static bool InSession(DateTime nowUtc, bool isTradingDay, DateTime openUtc, DateTime closeUtc) =>
        isTradingDay && nowUtc >= openUtc && nowUtc < closeUtc + AfterClose;

    /// <summary>
    /// The day a run by hand checks: today once its session is over, else the last trading
    /// day before it (before the open, Dhan's values are still the last session's).
    /// </summary>
    public static DateOnly LastClosedDay(DateTime nowUtc, Func<DateOnly, bool> isTradingDay, DateTime todayCloseUtc)
    {
        var today = IstTime.DateOf(nowUtc);
        if (isTradingDay(today) && nowUtc >= todayCloseUtc + AfterClose) return today;
        var day = today.AddDays(-1);
        for (int i = 0; i < 15 && !isTradingDay(day); i++) day = day.AddDays(-1);
        return day;
    }
}

/// <summary>The day's one alert. Code puts every word together; no model writes any of it.</summary>
public static class DhanTechnicalCheckText
{
    /// <summary>Symbols listed at most; the rest are counted.</summary>
    public const int MaxListed = 10;

    /// <summary>
    /// <code>
    /// &lt;b&gt;Indicator cross-check&lt;/b&gt; · Wed 2 Dec (Dhan)
    /// 1 of 14 outside tolerance:
    /// • NIFTY 50, 5-minute: RSI 14 ours 67.42, Dhan 71.90 (tolerance 3.00)
    /// </code>
    /// Null when nothing compared was outside its tolerance.
    /// </summary>
    public static string? Alert(DhanTechnicalCheckReport report)
    {
        var pairs = report.Rows.GroupBy(r => (r.Symbol, r.Timeframe)).ToList();
        var off = pairs.Where(p => p.First().Status is DhanTechnicalComparison.Mismatch or DhanTechnicalComparison.Candles).ToList();
        if (off.Count == 0) return null;

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"<b>Indicator cross-check</b> · {report.Day.ToString("ddd d MMM", CultureInfo.InvariantCulture)} (Dhan)\n{off.Count} of {pairs.Count} outside tolerance:");
        foreach (var pair in off.Take(MaxListed))
        {
            var first = pair.First();
            string what = $"{Html(DhanTechnicalSymbols.Display(first.Symbol))}, {Length(first.Timeframe)}";
            if (first.Status == DhanTechnicalComparison.Candles)
            {
                var sma = pair.First(r => r.Indicator == DhanTechnicalTolerance.Anchor);
                text.Append(CultureInfo.InvariantCulture, $"\n• {what}: the candles differ, SMA 20 ours {Number(sma.Ours)}, Dhan {Number(sma.Dhan)}");
                continue;
            }

            var outside = pair.Where(r => r.Within == false)
                .Select(r => $"{Name(r.Indicator)} ours {Number(r.Ours)}, Dhan {Number(r.Dhan)} (tolerance {Number(r.Tolerance)})");
            text.Append(CultureInfo.InvariantCulture, $"\n• {what}: {string.Join("; ", outside)}");
        }

        if (off.Count > MaxListed) text.Append(CultureInfo.InvariantCulture, $"\n… and {off.Count - MaxListed} more");
        int skipped = pairs.Count(p => p.First().Status == DhanTechnicalComparison.Skipped);
        if (skipped > 0) text.Append(CultureInfo.InvariantCulture, $"\n{skipped} not compared.");
        text.Append("\nEvery value: GET /api/Dhan/technical/cross-check");
        return text.ToString();
    }

    private static string Length(string timeframe) => timeframe == DhanTechnicalTimeframe.Daily ? "daily" : $"{timeframe}-minute";

    private static string Name(string indicator) => indicator switch
    {
        "MACD_HIST" => "MACD histogram",
        _ => indicator.Replace('_', ' '),
    };

    private static string Number(double? value) => value is double v ? v.ToString("0.00", CultureInfo.InvariantCulture) : "none";

    private static string Html(string text) => WebUtility.HtmlEncode(text);
}
