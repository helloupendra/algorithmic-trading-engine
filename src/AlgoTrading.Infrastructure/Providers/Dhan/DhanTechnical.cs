using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

// Dhan's Technical Data (POST /data/technical, ₹999 plan): SMA and EMA 5 to 200,
// RSI, MACD, Stochastic, ATR, ADX and pivots for an NSE stock (NSE_EQ) or an index
// (IDX_I), on 1, 5 or 15-minute candles or daily ones, "as of the latest closed
// candle". A data API: 5 requests a second and 100,000 a day per account, shared
// with the live desk's history and chain calls, so every call goes through
// DhanApiClient's rate gate, a short cache and a daily ceiling of this process's own.
//
// Read live on 3 Dec 2026, the answer's shape is not the placeholder on Dhan's page:
//   {"securityId":"2885","timeframe":"D","data":{
//     "SMA":[{"period":20,"value":1349.98,"action":"Bullish"}, …],
//     "EMA":[…], "RSI":{"value":62.45,"action":"Neutral"}, "MACD_HIST":{…},
//     "STOCH":{…}, "STOCHRSI":{…}, "ATR":{…}, "ADX":{…}, "UO":{…}, "ROC":{…}, "WILLR":{…},
//     "PIVOT":{"Classic":{"PP":…,"R1":…,"S1":…}, "Fibonacci":{…}, "Camarilla":{…}}}}
// It names no candle: the values are "as of the latest closed candle", and that
// night the daily values were still a session behind while the 5-minute ones were
// on the last session's 15:25 candle.

/// <summary>One indicator Dhan computes: its request identifier, what it is, its fixed parameters, and the scale its value is on.</summary>
public sealed record DhanIndicatorInfo(string Id, string Name, string Parameters, string Scale);

/// <summary>Dhan's indicator identifiers (the annexure's "Market Analytics" tables) and what each one is.</summary>
public static class DhanTechnicalCatalog
{
    /// <summary>The value is a price: rupees for a stock, points for an index.</summary>
    public const string PriceScale = "price";

    public const string ZeroToHundred = "0 to 100";

    /// <summary>Every identifier Dhan documents. One call asks for all of them: it costs the same as one.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        "SMA_5", "SMA_10", "SMA_20", "SMA_50", "SMA_100", "SMA_200",
        "EMA_5", "EMA_10", "EMA_20", "EMA_50", "EMA_100", "EMA_200",
        "RSI_14", "MACD_HIST", "STOCH", "STOCHRSI_14", "ATR_14", "ADX_14", "UO", "ROC", "WILLR",
        "PIVOT_CLASSIC", "PIVOT_FIBONACCI", "PIVOT_CAMARILLA",
    ];

    private static readonly Dictionary<string, DhanIndicatorInfo> Fixed = new(StringComparer.Ordinal)
    {
        ["RSI_14"] = new("RSI_14", "Relative strength index (Wilder)", "14 candles", ZeroToHundred),
        ["MACD_HIST"] = new("MACD_HIST", "MACD histogram: the MACD line minus its signal line", "fast 12, slow 26, signal 9", PriceScale),
        ["STOCH"] = new("STOCH", "Stochastic oscillator", "K 9, D 6", ZeroToHundred),
        ["STOCHRSI_14"] = new("STOCHRSI_14", "Stochastic RSI", "14 candles", ZeroToHundred),
        ["ATR_14"] = new("ATR_14", "Average true range", "14 candles", PriceScale),
        ["ADX_14"] = new("ADX_14", "Average directional index: trend strength, not direction", "14 candles", ZeroToHundred),
        ["UO"] = new("UO", "Ultimate oscillator", "7, 14 and 28 candles", ZeroToHundred),
        ["ROC"] = new("ROC", "Rate of change", "12 candles", "percent"),
        ["WILLR"] = new("WILLR", "Williams %R", "14 candles", "-100 to 0"),
        ["PIVOT_CLASSIC"] = new("PIVOT_CLASSIC", "Classic floor pivots", "the previous session's high, low and close", PriceScale),
        ["PIVOT_FIBONACCI"] = new("PIVOT_FIBONACCI", "Fibonacci pivots", "the previous session's high, low and close", PriceScale),
        ["PIVOT_CAMARILLA"] = new("PIVOT_CAMARILLA", "Camarilla pivots", "the previous session's high, low and close", PriceScale),
    };

    /// <summary>What an identifier is; a generic entry for one Dhan adds before this table knows it.</summary>
    public static DhanIndicatorInfo Info(string id)
    {
        if (Fixed.TryGetValue(id, out var info)) return info;
        var parts = id.Split('_', 2);
        if (parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int period))
        {
            if (parts[0] == "SMA") return new(id, "Simple moving average", $"{period} candles", PriceScale);
            if (parts[0] == "EMA") return new(id, "Exponential moving average", $"{period} candles", PriceScale);
        }

        return new(id, id, string.Empty, string.Empty);
    }
}

/// <summary>Dhan's timeframes for Technical Data: 1, 5 and 15-minute candles, and daily (<c>D</c>).</summary>
public static class DhanTechnicalTimeframe
{
    public const string Daily = "D";
    public const string FiveMinutes = "5";

    /// <summary>"D", "1D", "day", "daily", "5", "5m", "15min"… to Dhan's "D", "1", "5" or "15".</summary>
    /// <exception cref="ArgumentException">Any other length: Dhan's page offers only these four.</exception>
    public static string Parse(string? text)
    {
        string canonical = ResolutionCodes.ToCandle(text);
        return canonical is "1" or "5" or "15" or Daily
            ? canonical
            : throw new ArgumentException($"Dhan's Technical Data is on 1, 5 or 15-minute candles or daily ones (D); '{text}' is none of them.");
    }

    public static bool IsIntraday(string timeframe) => timeframe != Daily;

    /// <summary>"daily candles", "5-minute candles".</summary>
    public static string Describe(string timeframe) => timeframe == Daily ? "daily candles" : $"{timeframe}-minute candles";
}

/// <summary>One value Dhan sent: the identifier it was asked by, the number, and Dhan's own reading of it ("Bullish", "Oversold").</summary>
public sealed record DhanTechnicalValue(string Id, double Value, string Reading);

/// <summary>One set of pivot levels: PP, R1–R3 and S1–S3.</summary>
public sealed record DhanPivotLevels(string Id, IReadOnlyDictionary<string, double> Levels);

/// <summary>Dhan's answer for one instrument and timeframe, as read.</summary>
public sealed record DhanTechnicalAnswer(IReadOnlyList<DhanTechnicalValue> Values, IReadOnlyList<DhanPivotLevels> Pivots, DateTime FetchedUtc)
{
    public double? ValueOf(string id) => Values.FirstOrDefault(v => v.Id == id)?.Value;
}

/// <summary>The request and the reading of Dhan's answer. Pure, so both shapes are pinned by tests.</summary>
public static class DhanTechnicalParse
{
    // A family Dhan answers under a shorter name than it is asked by.
    private static readonly Dictionary<string, string> Renamed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RSI"] = "RSI_14",
        ["STOCHRSI"] = "STOCHRSI_14",
        ["ATR"] = "ATR_14",
        ["ADX"] = "ADX_14",
    };

    /// <summary>The request body, with Dhan's exact field names.</summary>
    public static Dictionary<string, object> Request(DhanInstrument instrument, string timeframe, IEnumerable<string> indicators) => new()
    {
        ["securityId"] = instrument.SecurityId.ToString(CultureInfo.InvariantCulture),
        ["exchangeSegment"] = instrument.Segment,
        ["instrument"] = instrument.Segment == DhanInstruments.IndexSegment ? "INDEX" : "EQUITY",
        ["timeframe"] = timeframe,
        ["indicators"] = indicators.ToArray(),
    };

    /// <summary>
    /// Every value under <c>data</c>, named by the identifier it is asked by: a family
    /// with periods ("SMA": [{period, value}]) as SMA_20; a single one ("RSI": {value})
    /// as RSI_14; the pivots ("PIVOT": {"Classic": {PP, R1, …}}) as PIVOT_CLASSIC. The
    /// placeholder on Dhan's page ("SMA_20": {value}) reads the same way.
    /// </summary>
    public static DhanTechnicalAnswer Answer(JsonElement root, DateTime fetchedUtc)
    {
        var values = new List<DhanTechnicalValue>();
        var pivots = new List<DhanPivotLevels>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return new DhanTechnicalAnswer(values, pivots, fetchedUtc);

        foreach (var family in data.EnumerateObject())
        {
            string name = family.Name.Trim().ToUpperInvariant();
            var e = family.Value;
            if (name == "PIVOT" && e.ValueKind == JsonValueKind.Object)
            {
                foreach (var set in e.EnumerateObject())
                {
                    if (Levels(set.Value) is { Count: > 0 } levels)
                        pivots.Add(new DhanPivotLevels("PIVOT_" + set.Name.Trim().ToUpperInvariant(), levels));
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray())
                {
                    if (Number(item, "period") is double period && Number(item, "value") is double value)
                        values.Add(new DhanTechnicalValue($"{name}_{period.ToString("0", CultureInfo.InvariantCulture)}", value, Reading(item)));
                }
            }
            else if (Number(e, "value") is double value)
            {
                values.Add(new DhanTechnicalValue(Renamed.GetValueOrDefault(name, name), value, Reading(e)));
            }
            else if (name.StartsWith("PIVOT_", StringComparison.Ordinal) && Levels(e) is { Count: > 0 } levels)
            {
                pivots.Add(new DhanPivotLevels(name, levels));
            }
        }

        return new DhanTechnicalAnswer(values, pivots, fetchedUtc);
    }

    private static Dictionary<string, double>? Levels(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var levels = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var level in e.EnumerateObject())
        {
            if (AsNumber(level.Value) is double v) levels[level.Name.Trim().ToUpperInvariant()] = v;
        }

        return levels;
    }

    private static string Reading(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? (a.GetString() ?? string.Empty).Trim() : string.Empty;

    private static double? Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? AsNumber(v) : null;

    /// <summary>A number, or a string holding one; null for anything else (null, "NA").</summary>
    internal static double? AsNumber(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetDouble(out double d) && double.IsFinite(d) => d,
        JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) => d,
        _ => null,
    };
}

/// <summary>A symbol Technical Data can be asked about: the platform's symbol, a name to show, and Dhan's instrument.</summary>
public sealed record DhanTechnicalSymbol(string Symbol, string Name, DhanInstrument Instrument);

/// <summary>A symbol that is not one Technical Data covers, or that has no Dhan id: the caller's mistake or a missing import, never Dhan's.</summary>
public sealed class DhanTechnicalSymbolException(string message, bool notFound) : ArgumentException(message)
{
    /// <summary>True when the symbol is fine but no Dhan id is known for it (404); false when it is not a stock or an index (400).</summary>
    public bool NotFound { get; } = notFound;
}

/// <summary>The process's daily ceiling on Technical Data calls was reached.</summary>
public sealed class DhanTechnicalBudgetException(string message) : InvalidOperationException(message);

/// <summary>From what a person or Ira types ("RELIANCE", "nifty", "NSE:INFY-EQ") to the platform's symbol. Pure.</summary>
public static class DhanTechnicalSymbols
{
    private static readonly Dictionary<string, string> IndexNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NIFTY"] = "NSE:NIFTY50-INDEX",
        ["NIFTY50"] = "NSE:NIFTY50-INDEX",
        ["NIFTY 50"] = "NSE:NIFTY50-INDEX",
        ["BANKNIFTY"] = "NSE:NIFTYBANK-INDEX",
        ["NIFTYBANK"] = "NSE:NIFTYBANK-INDEX",
        ["NIFTY BANK"] = "NSE:NIFTYBANK-INDEX",
        ["FINNIFTY"] = "NSE:FINNIFTY-INDEX",
        ["MIDCPNIFTY"] = "NSE:MIDCPNIFTY-INDEX",
        ["NIFTYNXT50"] = "NSE:NIFTYNXT50-INDEX",
        ["NIFTY NEXT 50"] = "NSE:NIFTYNXT50-INDEX",
        ["INDIAVIX"] = "NSE:INDIAVIX-INDEX",
        ["INDIA VIX"] = "NSE:INDIAVIX-INDEX",
        ["SENSEX"] = "BSE:SENSEX-INDEX",
        ["BANKEX"] = "BSE:BANKEX-INDEX",
    };

    private static readonly Dictionary<string, string> IndexDisplay = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NSE:NIFTY50-INDEX"] = "NIFTY 50",
        ["NSE:NIFTYBANK-INDEX"] = "NIFTY BANK",
        ["NSE:FINNIFTY-INDEX"] = "NIFTY FIN SERVICE",
        ["NSE:MIDCPNIFTY-INDEX"] = "NIFTY MID SELECT",
        ["NSE:NIFTYNXT50-INDEX"] = "NIFTY NEXT 50",
        ["NSE:INDIAVIX-INDEX"] = "INDIA VIX",
        ["BSE:SENSEX-INDEX"] = "SENSEX",
        ["BSE:BANKEX-INDEX"] = "BANKEX",
    };

    /// <summary>The platform's symbol: an index by its usual name, any other bare name as an NSE share; a full symbol as given.</summary>
    public static string Canonical(string? text)
    {
        string s = (text ?? string.Empty).Trim().ToUpperInvariant();
        if (s.Length == 0) throw new DhanTechnicalSymbolException("A symbol is required: NSE:RELIANCE-EQ, RELIANCE or NIFTY.", notFound: false);
        if (s.Contains(':')) return s;
        return IndexNames.TryGetValue(s, out var index) ? index : DhanFnoStocks.EquitySymbol(s);
    }

    /// <summary>"NIFTY 50" for an index, "RELIANCE" for a share, the symbol itself otherwise.</summary>
    public static string Display(string symbol) =>
        IndexDisplay.TryGetValue(symbol, out var name) ? name : DhanFnoStocks.NameOf(symbol) ?? symbol;
}

/// <summary>
/// Dhan's answers kept briefly, one per instrument and timeframe, and the process's
/// count of calls in the IST day. A singleton: the budget is the account's.
/// </summary>
/// <remarks>
/// A value can only change when a candle closes, so an answer is kept for about a
/// candle's share of time: 30 seconds on 1-minute candles, a minute on 5, two on 15, ten
/// on daily ones. A failed call is not kept, so the next caller asks again. Two callers
/// asking for the same instrument in the same instant each make a call: sharing one
/// would hand the second caller a call running on the first one's request scope.
/// </remarks>
public sealed class DhanTechnicalCache
{
    /// <summary>Answers kept before the expired ones are swept out.</summary>
    private const int SweepAbove = 1000;

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (DhanTechnicalAnswer Answer, DateTime KeptUtc)> _answers = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private DateOnly _countDay;
    private int _count;

    public DhanTechnicalCache() : this(TimeProvider.System) { }

    public DhanTechnicalCache(TimeProvider time) => _time = time;

    public static TimeSpan TimeToLive(string timeframe) => timeframe switch
    {
        "1" => TimeSpan.FromSeconds(30),
        "5" => TimeSpan.FromMinutes(1),
        "15" => TimeSpan.FromMinutes(2),
        _ => TimeSpan.FromMinutes(10),
    };

    /// <summary>Calls made so far in the current IST day.</summary>
    public int CallsToday
    {
        get
        {
            lock (_gate) return _countDay == Today() ? _count : 0;
        }
    }

    /// <summary>
    /// The kept answer while it is fresh (<c>Cached</c> true), else a new call when the
    /// day's ceiling allows one.
    /// </summary>
    /// <exception cref="DhanTechnicalBudgetException">A new call would pass <paramref name="maxCallsPerDay"/>.</exception>
    public async Task<(DhanTechnicalAnswer Answer, bool Cached)> GetAsync(
        string key, string timeframe, int maxCallsPerDay, Func<CancellationToken, Task<DhanTechnicalAnswer>> fetch, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (_answers.TryGetValue(key, out var kept) && now < kept.KeptUtc + TimeToLive(timeframe))
            return (kept.Answer, true);

        Reserve(maxCallsPerDay);
        var answer = await fetch(cancellationToken);
        now = _time.GetUtcNow().UtcDateTime;
        if (_answers.Count > SweepAbove)
        {
            foreach (var (k, a) in _answers)
            {
                if (now - a.KeptUtc > TimeToLive(DhanTechnicalTimeframe.Daily)) _answers.TryRemove(k, out _);
            }
        }

        _answers[key] = (answer, now);
        return (answer, false);
    }

    private void Reserve(int maxCallsPerDay)
    {
        lock (_gate)
        {
            var today = Today();
            if (_countDay != today)
            {
                _countDay = today;
                _count = 0;
            }

            if (_count >= maxCallsPerDay)
            {
                throw new DhanTechnicalBudgetException(
                    $"This process has made its {maxCallsPerDay:N0} Technical Data calls for today (Dhan:Technical:MaxCallsPerDay) and asks again after midnight IST: " +
                    "the data-API quota is shared with the live desk.");
            }

            // Counted before the call: a refused call spends Dhan's quota too.
            _count++;
        }
    }

    private DateOnly Today() => IstTime.DateOf(_time.GetUtcNow().UtcDateTime);
}

/// <summary>What one read returned: the symbol, the timeframe, Dhan's values, and whether they came from the cache.</summary>
public sealed record DhanTechnicalLookup(DhanTechnicalSymbol Symbol, string Timeframe, DhanTechnicalAnswer Answer, bool Cached);

/// <summary>
/// Reads Dhan's Technical Data for a platform symbol: resolves it to Dhan's instrument,
/// then asks for every indicator through the cache.
/// </summary>
public sealed class DhanTechnicalReader
{
    private readonly DhanApiClient _api;
    private readonly ISymbolMapper _symbols;
    private readonly DhanTechnicalCache _cache;
    private readonly IOptionsMonitor<DhanSettings> _settings;

    public DhanTechnicalReader(DhanApiClient api, ISymbolMapper symbols, DhanTechnicalCache cache, IOptionsMonitor<DhanSettings> settings)
    {
        _api = api;
        _symbols = symbols;
        _cache = cache;
        _settings = settings;
    }

    /// <summary>
    /// The instrument for <paramref name="text"/>: an index from the fixed table, a share
    /// from the instrument import's rows. Technical Data covers NSE shares (NSE_EQ) and
    /// indices (IDX_I) only.
    /// </summary>
    /// <exception cref="DhanTechnicalSymbolException">Not a share or an index, or no Dhan id is known for it.</exception>
    public async Task<DhanTechnicalSymbol> ResolveAsync(string? text, CancellationToken cancellationToken = default)
    {
        string symbol = DhanTechnicalSymbols.Canonical(text);
        if (DhanInstruments.Indices.TryGetValue(symbol, out var index))
            return new DhanTechnicalSymbol(symbol, DhanTechnicalSymbols.Display(symbol), index);

        if (!symbol.StartsWith("NSE:", StringComparison.Ordinal) || !symbol.EndsWith("-EQ", StringComparison.Ordinal))
        {
            throw new DhanTechnicalSymbolException(
                $"{symbol}: Dhan's Technical Data covers NSE shares (NSE:RELIANCE-EQ) and indices (NSE:NIFTY50-INDEX) only.", notFound: false);
        }

        string mapped = await _symbols.ToVendorAsync(symbol, DhanProvider.Key, cancellationToken);
        return DhanInstrument.Parse(mapped) is { Segment: DhanInstruments.NseEquity } instrument
            ? new DhanTechnicalSymbol(symbol, DhanTechnicalSymbols.Display(symbol), instrument)
            : throw new DhanTechnicalSymbolException(
                $"No Dhan security id is known for {symbol}. Is it an NSE share? If it is, run the Dhan instrument import (POST /api/Dhan/instruments/import).",
                notFound: true);
    }

    /// <summary>Every indicator for <paramref name="symbol"/> on <paramref name="timeframe"/> ("1", "5", "15" or "D").</summary>
    public async Task<DhanTechnicalLookup> GetAsync(DhanTechnicalSymbol symbol, string timeframe, CancellationToken cancellationToken = default)
    {
        var instrument = symbol.Instrument;
        string key = $"{instrument.Segment}:{instrument.SecurityId.ToString(CultureInfo.InvariantCulture)}:{timeframe}";
        var (answer, cached) = await _cache.GetAsync(key, timeframe, Math.Max(0, _settings.CurrentValue.Technical.MaxCallsPerDay), async ct =>
        {
            using var document = await _api.PostAsync("/data/technical", DhanTechnicalParse.Request(instrument, timeframe, DhanTechnicalCatalog.All), DhanRateClass.Data, ct);
            return DhanTechnicalParse.Answer(document.RootElement, DateTime.UtcNow);
        }, cancellationToken);

        return new DhanTechnicalLookup(symbol, timeframe, answer, cached);
    }
}
