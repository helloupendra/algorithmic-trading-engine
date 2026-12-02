using System.Globalization;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

// Dhan's Company Info (POST /data/companyinfo): market cap, sector and industry, PE,
// PB, ROE, ROCE, debt to equity, dividend yield, and the promoter, FII, DII and public
// holding with the quarter's change. One call per stock; the F&O stocks (about 210)
// are recorded once a week into dhan_company_info, each week's snapshot kept.
//
// Read live on 3 Dec 2026, Dhan sends the figures as JSON numbers, not the strings its
// annexure lists, and null for one it does not have (RELIANCE's ROE and the holdings'
// REPORTING_PERIOD were null). Both are read.

/// <summary>The request and the reading of Dhan's answer. Pure, so pinned by tests.</summary>
public static class DhanCompanyInfoParse
{
    /// <summary>All three sections: the overview (CO), the ratios (RATIOS) and the shareholding (SHP).</summary>
    public static readonly IReadOnlyList<string> Metrics = ["CO", "RATIOS", "SHP"];

    /// <summary>The request body, with Dhan's exact field names.</summary>
    public static Dictionary<string, object> Request(long securityId) => new()
    {
        ["securityId"] = securityId.ToString(CultureInfo.InvariantCulture),
        ["exchangeSegment"] = DhanInstruments.NseEquity,
        ["instrument"] = "EQUITY",
        ["metrics"] = Metrics.ToArray(),
    };

    /// <summary>One stock's row for the week; null when the answer holds none of the three sections.</summary>
    public static DhanCompanyInfoSnapshot? Snapshot(JsonElement root, string symbol, long securityId, DateOnly weekOf, DateTime takenUtc)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        var co = Section(data, "CO");
        var ratios = Section(data, "RATIOS");
        var shp = Section(data, "SHP");
        if (co is null && ratios is null && shp is null) return null;

        return new DhanCompanyInfoSnapshot
        {
            WeekOf = weekOf,
            TakenUtc = takenUtc,
            Symbol = symbol,
            SecurityId = securityId,
            MarketCapCr = Number(co, "MARKET_CAP"),
            Sector = Text(co, "SECTOR", 120),
            Industry = Text(co, "INDUSTRY", 160),
            DividendYield = Number(co, "DIVIDEND_YIELD"),
            Eps = Number(co, "EPS"),
            EbitdaCr = Number(co, "EBITDA"),
            BookValue = Number(co, "BOOK_VALUE"),
            High52Week = Number(co, "FIFTY_TWO_WEEK_HIGH"),
            Low52Week = Number(co, "FIFTY_TWO_WEEK_LOW"),
            PeRatio = Number(ratios, "PE_RATIO"),
            PbRatio = Number(ratios, "PB_RATIO"),
            DebtToEquity = Number(ratios, "DEBT_TO_EQUITY"),
            PeToSectorPe = Number(ratios, "PE_TO_SECTOR_PE"),
            Roe = Number(ratios, "ROE"),
            Roce = Number(ratios, "ROCE"),
            ReportingPeriod = Text(shp, "REPORTING_PERIOD", 16),
            PromoterHolding = Number(shp, "PROMOTER_HOLDING"),
            FiiHolding = Number(shp, "FII_HOLDING"),
            FiiHoldingChange = Number(shp, "CHANGE_IN_FII_HOLDING"),
            DiiHolding = Number(shp, "DII_HOLDING"),
            DiiHoldingChange = Number(shp, "CHANGE_IN_DII_HOLDING"),
            PublicHolding = Number(shp, "PUBLIC_HOLDING"),
            RawJson = data.GetRawText(),
        };
    }

    private static JsonElement? Section(JsonElement data, string name) =>
        data.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.Object ? s : null;

    /// <summary>A number or a string holding one, rounded to the column's four places; null for null, "", "NA" or a missing field.</summary>
    private static decimal? Number(JsonElement? section, string name)
    {
        if (section is not { } s || !s.TryGetProperty(name, out var v)) return null;
        decimal? value = v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetDecimal(out decimal d) => d,
            JsonValueKind.String when decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal d) => d,
            _ => null,
        };
        return value is decimal x ? Math.Round(x, 4, MidpointRounding.AwayFromZero) : null;
    }

    /// <summary>A string, or a number written out (REPORTING_PERIOD is "202609" in the annexure, a number in practice).</summary>
    private static string Text(JsonElement? section, string name, int max)
    {
        if (section is not { } s || !s.TryGetProperty(name, out var v)) return string.Empty;
        string text = v.ValueKind switch
        {
            JsonValueKind.String => (v.GetString() ?? string.Empty).Trim(),
            JsonValueKind.Number => v.GetRawText(),
            _ => string.Empty,
        };
        return text.Length > max ? text[..max] : text;
    }
}

/// <summary>What one weekly run did: the stocks it had to record, what it stored, and what it could not.</summary>
public sealed record DhanCompanyInfoReport(int Stocks, int Stored, int AlreadyStored, IReadOnlyList<string> Unmapped, IReadOnlyList<string> Failures);

/// <summary>
/// Records a week's Company Info for every F&amp;O stock not yet recorded that week: one
/// call each through the rate gate, about 210 calls, a minute's work at the data-API pace.
/// </summary>
/// <remarks>
/// A run that stops halfway (a restart, a refused token) keeps what it stored and the
/// next run that week asks only for the rest. A stock Dhan refuses costs only its own row.
/// </remarks>
public sealed class DhanCompanyInfoRecorder
{
    /// <summary>Rows saved together, so a run cut short keeps most of what it fetched.</summary>
    private const int SaveEvery = 25;

    private readonly DhanApiClient _api;
    private readonly TradingDbContext _db;
    private readonly ISymbolMapper _symbols;
    private readonly ILogger<DhanCompanyInfoRecorder> _logger;

    public DhanCompanyInfoRecorder(DhanApiClient api, TradingDbContext db, ISymbolMapper symbols, ILogger<DhanCompanyInfoRecorder> logger)
    {
        _api = api;
        _db = db;
        _symbols = symbols;
        _logger = logger;
    }

    public async Task<DhanCompanyInfoReport> RecordWeekAsync(DateOnly weekOf, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var stocks = await DhanFnoStocks.NamesAsync(_db, IstTime.DateOf(nowUtc), cancellationToken);
        var have = (await _db.DhanCompanyInfo.AsNoTracking().Where(c => c.WeekOf == weekOf).Select(c => c.Symbol).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var todo = stocks.Where(s => !have.Contains(s)).Order(StringComparer.Ordinal).ToList();

        var vendor = todo.Count == 0
            ? new Dictionary<string, string>()
            : await _symbols.ToVendorManyAsync(todo.Select(DhanFnoStocks.EquitySymbol).ToList(), DhanProvider.Key, cancellationToken);

        var unmapped = new List<string>();
        var failures = new List<string>();
        var batch = new List<DhanCompanyInfoSnapshot>();
        int stored = 0;
        foreach (var name in todo)
        {
            if (!vendor.TryGetValue(DhanFnoStocks.EquitySymbol(name), out var mapped) ||
                DhanInstrument.Parse(mapped) is not { Segment: DhanInstruments.NseEquity } instrument)
            {
                unmapped.Add(name);
                continue;
            }

            try
            {
                using var answer = await _api.PostAsync("/data/companyinfo", DhanCompanyInfoParse.Request(instrument.SecurityId), DhanRateClass.Data, cancellationToken);
                if (DhanCompanyInfoParse.Snapshot(answer.RootElement, name, instrument.SecurityId, weekOf, DateTime.UtcNow) is { } row) batch.Add(row);
                else failures.Add($"{name}: Dhan's answer had no CO, RATIOS or SHP section");
            }
            catch (DhanApiException ex) when (ex.StopsEverything)
            {
                // Nothing more will answer; what was fetched is kept, and the next run asks for the rest only.
                await SaveAsync(batch, cancellationToken);
                throw;
            }
            catch (Exception ex) when (ex is DhanApiException or HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                failures.Add($"{name}: {ex.Message}");
            }

            if (batch.Count >= SaveEvery) stored += await SaveAsync(batch, cancellationToken);
        }

        stored += await SaveAsync(batch, cancellationToken);

        _logger.LogDebug("Dhan company info, week of {Week}: {Stored} stored, {Unmapped} without a Dhan id, {Failed} refused.", weekOf, stored, unmapped.Count, failures.Count);
        return new DhanCompanyInfoReport(stocks.Count, stored, have.Count, unmapped, failures);
    }

    private async Task<int> SaveAsync(List<DhanCompanyInfoSnapshot> batch, CancellationToken cancellationToken)
    {
        int count = batch.Count;
        if (count == 0) return 0;
        _db.DhanCompanyInfo.AddRange(batch);
        await _db.SaveChangesAsync(cancellationToken);
        _db.ChangeTracker.Clear();
        batch.Clear();
        return count;
    }
}

/// <summary>When the weekly snapshot is taken. Pure, so every rule is a test.</summary>
/// <remarks>
/// <para>
/// Saturday morning, the same day every week, and not "the first non-trading day of the
/// week". Market cap, PE and PB move with the price, so a snapshot after the week's last
/// session is the week's closing picture, and snapshots a fixed seven days apart compare
/// like with like. The first non-trading day would wander to a mid-week holiday (Diwali,
/// a Wednesday election holiday) and photograph the week half-way through.
/// </para>
/// <para>
/// On a Saturday no Dhan call is made by the desk itself (no chain, no movers, no
/// warm-ups), so the 210 calls share the data-API budget with nothing. When Saturday is
/// a trading day (NSE has held special Saturday sessions, Budget days among them), the
/// snapshot moves to Sunday; with neither free, that week has none. A snapshot missed on
/// Saturday (the API down) is taken late on Sunday, never during the next week.
/// </para>
/// </remarks>
public static class DhanCompanyInfoSchedule
{
    /// <summary>The Monday of the IST week (Monday to Sunday) <paramref name="day"/> is in.</summary>
    public static DateOnly WeekOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>The week's Saturday, or its Sunday when Saturday trades; null when both do.</summary>
    public static DateOnly? SnapshotDay(DateOnly weekOf, Func<DateOnly, bool> isTradingDay)
    {
        foreach (var day in new[] { weekOf.AddDays(5), weekOf.AddDays(6) })
        {
            if (!isTradingDay(day)) return day;
        }

        return null;
    }

    /// <summary>
    /// The week whose snapshot is due now: from <paramref name="runAtIst"/> on its snapshot
    /// day to the end of that week's Sunday, and only while today is not a trading day.
    /// </summary>
    public static DateOnly? Due(DateTime nowUtc, TimeSpan runAtIst, Func<DateOnly, bool> isTradingDay)
    {
        var now = IstTime.ToIst(nowUtc);
        var today = DateOnly.FromDateTime(now);
        var weekOf = WeekOf(today);
        if (SnapshotDay(weekOf, isTradingDay) is not { } day || today < day || isTradingDay(today)) return null;
        return today > day || now.TimeOfDay >= runAtIst ? weekOf : null;
    }
}
