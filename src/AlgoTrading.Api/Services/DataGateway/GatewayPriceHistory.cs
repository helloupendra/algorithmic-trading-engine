using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/price-history</c>: a symbol's prices, summarised. <c>interval=day</c> (the default): OHLC per day
/// over a date range with each day's change. <c>interval=15m</c> or <c>5m</c>: one day's bars with each bar's change.
/// Both with a summary (the range's or the day's open, high, low, last and change).
/// </summary>
/// <remarks>
/// <para>
/// Days come from the daily candles; the days the nightly archive has not built yet (today, while the session runs)
/// from the 5-minute candles or, failing those, the live 1-minute bars, and say so in <c>basis</c>. Bars come from the
/// candles of their length, else the 1-minute candles or the live 1-minute bars added up.
/// </para>
/// <para>
/// Every read is a range of one (symbol, resolution) on the candles' or live bars' unique index: at most
/// <see cref="MaxDays"/> daily rows, or one day (a week, to fill the newest days) of minute bars.
/// </para>
/// </remarks>
public sealed class GatewayPriceHistory(TradingDbContext db, DataGatewaySymbols symbols)
{
    public const int DefaultDays = 30, MaxDays = 1830, DefaultDailyRows = 50, DefaultBars = 75, MaxRows = 100;

    /// <summary>How far back days missing from the daily candles are built from minute bars.</summary>
    private const int FillDays = 7;

    private const string LiveResolution = "1m";

    public const string DailySource = "the desk's candle store (candles: daily candles from the brokers' history and the nightly archive; live 1-minute bars for the days not archived yet)";

    public const string IntradaySource = "the desk's candle store (candles: 1/5/15-minute candles from the nightly archive and the brokers' history; live_bars: today's 1-minute bars)";

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("symbol", "interval", "from", "to", "date", "limit");
        var symbol = await symbols.ResolveAsync(query.Required("symbol", 40, "NIFTY"), "symbol", cancellationToken);
        int? minutes = Interval(query.Text("interval", 10));
        return minutes is int size
            ? await BarsAsync(query, symbol, size, cancellationToken)
            : await DaysAsync(query, symbol, cancellationToken);
    }

    // ------------------------------------------------------------------
    // Days
    // ------------------------------------------------------------------

    private async Task<DataGatewayAnswer> DaysAsync(DataGatewayQuery query, DataGatewaySymbol symbol, CancellationToken cancellationToken)
    {
        if (query.Text("date", 20) is not null)
            throw DataGatewayRefusal.BadRequest("date is for intraday bars (interval=5m or 15m); for days, give from and to.");
        var (from, to) = query.Range("from", "to", DefaultDays, MaxDays);
        int limit = query.Int("limit", 1, MaxRows) ?? DefaultDailyRows;

        // Ten days before the range: the close the first day's change is measured from.
        var startUtc = IstTime.StartOfDayUtc(from.AddDays(-10));
        var endUtc = IstTime.StartOfDayUtc(to.AddDays(1));
        var days = (await db.Candles.AsNoTracking()
                .Where(c => c.Symbol == symbol.Symbol && c.Resolution == "D" && c.TimeStampUtc >= startUtc && c.TimeStampUtc < endUtc)
                .OrderBy(c => c.TimeStampUtc)
                .Select(c => new Bar(c.TimeStampUtc, c.Open, c.High, c.Low, c.Close, c.Volume))
                .ToListAsync(cancellationToken))
            .Select(b => new Day(IstTime.DateOf(b.StartUtc), b, "daily candle", null))
            .ToList();

        // The newest days the archive has not built yet, from minute bars: never more than a week of them.
        var fillFrom = new[] { from, to.AddDays(-(FillDays - 1)), days.Count > 0 ? days[^1].Date.AddDays(1) : from }.Max();
        if (fillFrom <= to) days.AddRange(await DaysFromMinutesAsync(symbol.Symbol, fillFrom, to, query.Today, cancellationToken));

        var inRange = days.Where(d => d.Date >= from && d.Date <= to).ToList();
        if (inRange.Count == 0)
            throw DataGatewayRefusal.NotFound($"No prices are stored for {symbol.Symbol} from {Date(from)} to {Date(to)}. The catalog lists what is covered.");

        decimal? previousClose = days.LastOrDefault(d => d.Date < from)?.Bar.Close;
        var rows = new List<object>(inRange.Count);
        decimal? before = previousClose;
        foreach (var d in inRange)
        {
            rows.Add(new
            {
                date = Date(d.Date),
                open = Money(d.Bar.Open),
                high = Money(d.Bar.High),
                low = Money(d.Bar.Low),
                close = Money(d.Bar.Close),
                changePercent = Change(before, d.Bar.Close),
                volume = d.Bar.Volume > 0 ? d.Bar.Volume : (long?)null,
                basis = d.Basis == "daily candle" ? null : d.Basis,
            });
            before = d.Bar.Close;
        }

        var high = inRange.MaxBy(d => d.Bar.High)!;
        var low = inRange.MinBy(d => d.Bar.Low)!;
        var last = inRange[^1];
        bool truncated = rows.Count > limit;
        return new DataGatewayAnswer
        {
            Dataset = "price-history",
            AsOfIst = last.ThroughUtc is DateTime through ? Ist(through) : Date(last.Date),
            Source = DailySource,
            Query = new { symbol = symbol.Symbol, name = symbol.Name, interval = "day", from = Date(from), to = Date(to), limit },
            Rows = Math.Min(rows.Count, limit),
            Truncated = truncated,
            Note = truncated ? $"The newest {limit} of {rows.Count} days are listed; the summary covers them all." : null,
            Summary = new
            {
                from = Date(inRange[0].Date),
                to = Date(last.Date),
                days = inRange.Count,
                previousClose = Money(previousClose),
                open = Money(inRange[0].Bar.Open),
                close = Money(last.Bar.Close),
                changePercent = Change(previousClose ?? inRange[0].Bar.Open, last.Bar.Close),
                changeIsFrom = previousClose is null ? "the first day's open" : "the close before the range",
                high = Money(high.Bar.High),
                highOn = Date(high.Date),
                low = Money(low.Bar.Low),
                lowOn = Date(low.Date),
            },
            Items = truncated ? rows.Skip(rows.Count - limit).ToList() : rows,
        };
    }

    /// <summary>Days from <paramref name="from"/> to <paramref name="to"/> added up from the 5-minute candles, else the live 1-minute bars.</summary>
    private async Task<List<Day>> DaysFromMinutesAsync(string symbol, DateOnly from, DateOnly to, DateOnly today, CancellationToken cancellationToken)
    {
        var startUtc = IstTime.StartOfDayUtc(from);
        var endUtc = IstTime.StartOfDayUtc(to.AddDays(1));
        var built = (await CandlesAsync(symbol, "5", startUtc, endUtc, cancellationToken))
            .GroupBy(b => IstTime.DateOf(b.StartUtc))
            .ToDictionary(g => g.Key, g => new Day(g.Key, Sum(g.ToList(), g.First().StartUtc), "5-minute candles", g.Last().StartUtc.AddMinutes(5)));

        foreach (var g in (await LiveBarsAsync(symbol, startUtc, endUtc, cancellationToken)).GroupBy(b => IstTime.DateOf(b.StartUtc)))
        {
            if (built.ContainsKey(g.Key)) continue;
            var list = g.ToList();
            // A day still being made says how far it got: the end of its last bar is the answer's time.
            built[g.Key] = new Day(g.Key, Sum(list, list[0].StartUtc), g.Key == today ? "live 1-minute bars (so far)" : "live 1-minute bars", list[^1].StartUtc.AddMinutes(1));
        }

        return built.Values.OrderBy(d => d.Date).ToList();
    }

    // ------------------------------------------------------------------
    // Bars
    // ------------------------------------------------------------------

    private async Task<DataGatewayAnswer> BarsAsync(DataGatewayQuery query, DataGatewaySymbol symbol, int size, CancellationToken cancellationToken)
    {
        var date = query.Date("date");
        TimeOnly? from = Clock(query, "from");
        TimeOnly? to = Clock(query, "to");
        if (from > to) throw DataGatewayRefusal.BadRequest("from is after to.");
        int limit = query.Int("limit", 1, MaxRows) ?? DefaultBars;
        if (date > query.Today) throw DataGatewayRefusal.BadRequest($"date is in the future; today is {Date(query.Today)} (IST).");

        var day = date ?? await LatestBarDayAsync(symbol.Symbol, cancellationToken)
            ?? throw DataGatewayRefusal.NotFound($"No intraday bars are stored for {symbol.Symbol}.");
        var startUtc = IstTime.StartOfDayUtc(day);
        var endUtc = IstTime.StartOfDayUtc(day.AddDays(1));

        // The candles of the asked length; else shorter ones added up (5 for 15, then 1); else the live bars.
        string basis = string.Empty;
        var bars = new List<Bar>();
        foreach (int shorter in new[] { size, 5, 1 }.Where(m => m <= size).Distinct())
        {
            string resolution = shorter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var read = await CandlesAsync(symbol.Symbol, resolution, startUtc, endUtc, cancellationToken);
            if (read.Count == 0) continue;
            bars = shorter == size ? read : Aggregate(read, size);
            basis = shorter == size ? $"{size}-minute candles" : $"{shorter}-minute candles, added up";
            break;
        }
        if (bars.Count == 0)
        {
            bars = Aggregate(await LiveBarsAsync(symbol.Symbol, startUtc, endUtc, cancellationToken), size);
            basis = day == query.Today ? "live 1-minute bars, added up (the day so far)" : "live 1-minute bars, added up";
        }
        if (bars.Count == 0)
            throw DataGatewayRefusal.NotFound($"No intraday bars are stored for {symbol.Symbol} on {Date(day)}. A weekend or a holiday has none; the catalog lists what is covered.");

        decimal? previousClose = await db.Candles.AsNoTracking()
            .Where(c => c.Symbol == symbol.Symbol && c.Resolution == "D" && c.TimeStampUtc < startUtc)
            .OrderByDescending(c => c.TimeStampUtc)
            .Select(c => (decimal?)c.Close)
            .FirstOrDefaultAsync(cancellationToken);

        var shown = bars.Where(b => InWindow(b.StartUtc, from, to)).ToList();
        if (shown.Count == 0)
            throw DataGatewayRefusal.NotFound($"No {size}-minute bars of {symbol.Symbol} on {Date(day)} between {from?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "the open"} and {to?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "the close"} IST.");

        var rows = new List<object>(shown.Count);
        decimal? before = bars.TakeWhile(b => b.StartUtc < shown[0].StartUtc).LastOrDefault()?.Close ?? previousClose;
        foreach (var b in shown)
        {
            rows.Add(new
            {
                timeIst = DataGatewayFormat.Clock(b.StartUtc),
                open = Money(b.Open),
                high = Money(b.High),
                low = Money(b.Low),
                close = Money(b.Close),
                changePercent = Change(before, b.Close),
                volume = b.Volume > 0 ? b.Volume : (long?)null,
            });
            before = b.Close;
        }

        var high = bars.MaxBy(b => b.High)!;
        var low = bars.MinBy(b => b.Low)!;
        bool truncated = rows.Count > limit;
        return new DataGatewayAnswer
        {
            Dataset = "price-history",
            AsOfIst = Ist(shown[^1].StartUtc.AddMinutes(size)),
            Source = IntradaySource,
            Query = new
            {
                symbol = symbol.Symbol,
                name = symbol.Name,
                interval = $"{size}m",
                date = Date(day),
                from = from?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                to = to?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                limit,
                timeIstIs = "each bar's start",
            },
            Rows = Math.Min(rows.Count, limit),
            Truncated = truncated,
            Note = truncated ? $"The last {limit} of {rows.Count} bars are listed; the summary covers the whole day. Narrow it with from and to (HH:mm)." : null,
            Summary = new
            {
                date = Date(day),
                basis,
                previousClose = Money(previousClose),
                open = Money(bars[0].Open),
                high = Money(high.High),
                highAtIst = DataGatewayFormat.Clock(high.StartUtc),
                low = Money(low.Low),
                lowAtIst = DataGatewayFormat.Clock(low.StartUtc),
                last = Money(bars[^1].Close),
                changePercent = Change(previousClose, bars[^1].Close),
                bars = bars.Count,
            },
            Items = truncated ? rows.Skip(rows.Count - limit).ToList() : rows,
        };
    }

    /// <summary>The IST day of the symbol's newest intraday bar: two probes of the unique indexes' ends.</summary>
    private async Task<DateOnly?> LatestBarDayAsync(string symbol, CancellationToken cancellationToken)
    {
        var candle = await db.Candles.AsNoTracking()
            .Where(c => c.Symbol == symbol && c.Resolution == "5")
            .MaxAsync(c => (DateTime?)c.TimeStampUtc, cancellationToken);
        var live = await db.LiveBars.AsNoTracking()
            .Where(b => b.Symbol == symbol && b.Resolution == LiveResolution)
            .MaxAsync(b => (DateTime?)b.BarStartUtc, cancellationToken);
        DateTime? newest = candle > live || live is null ? candle : live;
        return newest is DateTime at ? IstTime.DateOf(at) : null;
    }

    // ------------------------------------------------------------------
    // Reading and adding up
    // ------------------------------------------------------------------

    private Task<List<Bar>> CandlesAsync(string symbol, string resolution, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken) =>
        db.Candles.AsNoTracking()
            .Where(c => c.Symbol == symbol && c.Resolution == resolution && c.TimeStampUtc >= fromUtc && c.TimeStampUtc < toUtc)
            .OrderBy(c => c.TimeStampUtc)
            .Select(c => new Bar(c.TimeStampUtc, c.Open, c.High, c.Low, c.Close, c.Volume))
            .ToListAsync(cancellationToken);

    private Task<List<Bar>> LiveBarsAsync(string symbol, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken) =>
        db.LiveBars.AsNoTracking()
            .Where(b => b.Symbol == symbol && b.Resolution == LiveResolution && b.BarStartUtc >= fromUtc && b.BarStartUtc < toUtc)
            .OrderBy(b => b.BarStartUtc)
            .Select(b => new Bar(b.BarStartUtc, b.Open, b.High, b.Low, b.Close, b.VolumeDelta))
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Bars of <paramref name="size"/> minutes from shorter ones, each starting on a multiple of its length from
    /// midnight. IST is UTC+05:30, a whole number of 5 and 15 minutes, so the UTC and IST boundaries agree (09:15).
    /// </summary>
    internal static List<Bar> Aggregate(IReadOnlyList<Bar> bars, int size) =>
        bars.GroupBy(b => new DateTime(b.StartUtc.Ticks - b.StartUtc.Ticks % TimeSpan.FromMinutes(size).Ticks, DateTimeKind.Utc))
            .OrderBy(g => g.Key)
            .Select(g => Sum(g.ToList(), g.Key))
            .ToList();

    private static Bar Sum(IReadOnlyList<Bar> bars, DateTime startUtc) =>
        new(startUtc, bars[0].Open, bars.Max(b => b.High), bars.Min(b => b.Low), bars[^1].Close, bars.Sum(b => b.Volume));

    private static bool InWindow(DateTime startUtc, TimeOnly? from, TimeOnly? to)
    {
        var at = TimeOnly.FromDateTime(IstTime.ToIst(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc)));
        return (from is null || at >= from) && (to is null || at <= to);
    }

    /// <summary>null for days; 5 or 15 for bars of that many minutes.</summary>
    private static int? Interval(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" or "day" or "d" or "1d" or "daily" => null,
        "15m" or "15" or "15min" => 15,
        "5m" or "5" or "5min" => 5,
        _ => throw DataGatewayRefusal.BadRequest("interval is day (the default), 15m or 5m."),
    };

    private static TimeOnly? Clock(DataGatewayQuery query, string name)
    {
        string? text = query.Text(name, 20);
        if (text is { Length: > 5 } && text.Contains('-'))
            throw DataGatewayRefusal.BadRequest($"For intraday bars, {name} is a time of day (HH:mm, IST); give the day as date=yyyy-MM-dd.");
        return query.Clock(name);
    }

    internal sealed record Bar(DateTime StartUtc, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

    /// <param name="ThroughUtc">For a day added up from minute bars, the end of its last bar; null for a daily candle.</param>
    private sealed record Day(DateOnly Date, Bar Bar, string Basis, DateTime? ThroughUtc);
}
