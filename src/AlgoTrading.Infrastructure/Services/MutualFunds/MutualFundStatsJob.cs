using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Services.MutualFunds;

/// <summary>
/// The nightly category ranking (<c>mf_scheme_stats</c>): each active growth-option scheme's 1, 3, 5 and 10-year
/// trailing returns to the newest full NAV day and its place among its peers by each, with the volatility and the
/// TER the fund explorer sorts by; and each fund type's past figures (<c>mf_type_stats</c>, <see cref="FundTypes"/>,
/// <see cref="FundTypeFigures"/>) from its direct-plan funds' figures.
/// </summary>
/// <remarks>
/// <para>
/// It reads each eligible scheme's daily NAVs from a month before the 10-year anniversary, or from the start of
/// 2016 when that is earlier (the worst fall's window, <see cref="FundTypeFigures.WorstFallFrom"/>), to the day,
/// <see cref="SeriesChunk"/> schemes a read, so no read holds more than a few hundred thousand rows, and computes in
/// memory: about nine million rows in a few dozen reads, after 23:45 IST with the other nightly jobs. The daily
/// series is needed to find NAV jumps that are not market moves (<see cref="NavJumps"/>: a unit's face-value change
/// read as a return gave liquid funds 68% a year until 8 Dec 2026).
/// </para>
/// <para>
/// The rules are the report's, on the same checked series (<see cref="NavJumps.Check"/>, then
/// <see cref="FundAnalytics.Trailing"/>): a period counts only when the stored history starts on or before its
/// anniversary, starts on the first NAV on or after the anniversary, within 7 days, and does not span a jump no
/// return is computed across. Peers: same fund type, or for an index fund or ETF the same index (<see cref="FundPeers"/>),
/// same plan, growth option, active, with a NAV on the day. Rank 1 is the highest return; equal returns share a rank.
/// </para>
/// <para>
/// The volatility is the report's (<see cref="FundAnalytics.Volatility"/>); the TER is the report's match, by the
/// scheme's name, of AMFI's disclosure within 45 days of the NAV day, and none when two TER schemes share the name.
/// </para>
/// </remarks>
public sealed class MutualFundStatsJob
{
    public static readonly IReadOnlyList<int> Years = [1, 3, 5, 10];

    /// <summary>Schemes whose daily NAVs (ten years and a month) are read together.</summary>
    public const int SeriesChunk = 100;

    /// <summary>How far back a TER may be in effect and still be the scheme's, in days (the report's window).</summary>
    public const int TerDays = 45;

    private readonly TradingDbContext _db;
    private readonly ILogger<MutualFundStatsJob> _logger;

    public MutualFundStatsJob(TradingDbContext db, ILogger<MutualFundStatsJob> logger)
    {
        _db = db;
        _logger = logger;
    }

    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Ranks every eligible scheme as of the newest full NAV day and replaces the table. Never throws for the database's faults.</summary>
    public async Task<MutualFundJobRun> RunAsync(string trigger, CancellationToken ct)
    {
        var started = Clock();
        try
        {
            var asOf = await MutualFundNavSync.LatestFullDateAsync(_db, ct);
            if (asOf is null) return Run(trigger, started, false, "No NAVs are stored yet.", null, 0);

            var (rows, types) = await ComputeAllAsync(asOf.Value, started, ct);
            _db.MutualFundSchemeStats.RemoveRange(await _db.MutualFundSchemeStats.ToListAsync(ct));
            _db.MutualFundSchemeStats.AddRange(rows);
            _db.MutualFundTypeStats.RemoveRange(await _db.MutualFundTypeStats.ToListAsync(ct));
            _db.MutualFundTypeStats.AddRange(types);
            await _db.SaveChangesAsync(ct);
            _db.ChangeTracker.Clear();

            string message = $"{rows.Count:N0} schemes ranked as of {FundAnalytics.Day(asOf.Value)}; "
                             + string.Join(", ", Years.Select(y => $"{rows.Count(r => Value(r, y) is not null):N0} with {y} year{(y == 1 ? "" : "s")}"))
                             + $"; {rows.Select(r => (r.PeerKey, r.Plan)).Distinct().Count():N0} peer groups"
                             + $"; {rows.Count(r => r.NavNote is not null):N0} with a NAV jump that is not a market move"
                             + $"; {types.Count:N0} fund types.";
            _logger.LogInformation("Mutual fund ranking ({Trigger}): {Message}", trigger, message);
            return Run(trigger, started, true, message, asOf, rows.Count);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex, "Mutual fund ranking ({Trigger}) failed: {Error}", trigger, ex.Message);
            return Run(trigger, started, false, $"Failed: {ex.Message}", null, 0);
        }
    }

    private MutualFundJobRun Run(string trigger, DateTime started, bool ok, string message, DateOnly? reached, int rows) => new()
    {
        Trigger = trigger,
        StartedUtc = started,
        FinishedUtc = Clock(),
        Ok = ok,
        Message = MutualFundAnalyticsSettings.Clip(message),
        Reached = reached,
        Rows = rows,
    };

    /// <summary>The rows for <paramref name="asOf"/>: every eligible scheme, its returns and ranks.</summary>
    public async Task<List<MutualFundSchemeStats>> ComputeAsync(DateOnly asOf, DateTime nowUtc, CancellationToken ct) =>
        (await ComputeAllAsync(asOf, nowUtc, ct)).Schemes;

    /// <summary>The scheme rows for <paramref name="asOf"/>, and each fund type's figures from its direct-plan funds.</summary>
    public async Task<(List<MutualFundSchemeStats> Schemes, List<MutualFundTypeStats> Types)> ComputeAllAsync(DateOnly asOf, DateTime nowUtc,
        CancellationToken ct)
    {
        var schemes = await _db.MutualFundSchemes.AsNoTracking()
            .Where(s => s.IsActive && s.Option == "growth" && (s.Plan == "direct" || s.Plan == "regular") && s.LastNavDate >= asOf)
            .Select(s => new { s.SchemeCode, s.SchemeName, s.Amc, s.Plan, s.Category, s.FirstNavDate })
            .ToListAsync(ct);
        var eligible = schemes
            .Select(s =>
            {
                var category = MutualFundCategories.Parse(s.Category);
                return (s.SchemeCode, s.SchemeName, s.Plan, s.FirstNavDate, Peer: FundPeers.Of(s.Category, s.SchemeName, s.Amc)?.Key, category.Debt,
                    Type: FundTypes.Of(s.Category, s.SchemeName));
            })
            .Where(s => s.Peer is not null)
            .ToList();
        var byType = new Dictionary<string, List<FundTypeFigures.Fund>>(StringComparer.Ordinal);

        var checks = await SeriesAsync(eligible.Select(s => (s.SchemeCode, s.Debt)).ToList(), asOf, ct);
        var ters = await TersAsync(asOf, ct);

        var rows = new List<MutualFundSchemeStats>();
        foreach (var s in eligible)
        {
            // A NAV on the day, after any cut: the end of every period.
            if (!checks.TryGetValue(s.SchemeCode, out var check) || check.Series.IsEmpty || check.Series.Last != asOf) continue;
            var series = check.Series;
            var row = new MutualFundSchemeStats { SchemeCode = s.SchemeCode, AsOfDate = asOf, PeerKey = s.Peer!, Plan = s.Plan, ComputedUtc = nowUtc };
            foreach (int years in Years)
            {
                var target = FundDates.YearsBefore(asOf, years);
                double? value = null;
                if (s.FirstNavDate is { } first && first <= target) value = PeriodReturn(series, target, asOf);
                Set(row, years, value, null, null);
            }

            if (FundAnalytics.Volatility(series, null) is { } vol)
                (row.Volatility, row.VolatilityYears) = (vol.Annualised, vol.Years);
            if (check.Headline is { } note)
                row.NavNote = note.Length <= 600 ? note : note[..599] + "…";
            if (ters.TryGetValue(MutualFundNames.Key(s.SchemeName), out var ter))
            {
                decimal? pct = s.Plan == "direct" ? ter.DirectTer : ter.RegularTer;
                if (pct is not null) (row.TerPct, row.TerDate) = ((double)pct.Value, ter.Date);
            }

            rows.Add(row);

            // A fund type's figures are its direct plans': the plan with the fund's own costs only.
            if (s.Plan == "direct" && s.Type is { } type)
            {
                if (!byType.TryGetValue(type.Id, out var funds)) byType[type.Id] = funds = [];
                funds.Add(new FundTypeFigures.Fund(s.SchemeCode, row.Return1y, row.Return3y, row.Return5y, row.Return10y, row.Volatility,
                    FundTypeFigures.WorstFallOf(series), FundTypeFigures.WorstYearOf(series)));
            }
        }

        foreach (int years in Years)
        {
            var ranks = Rank(rows.Select(r => (r.SchemeCode, Group: $"{r.PeerKey}#{r.Plan}", Value(r, years))));
            foreach (var row in rows)
            {
                if (ranks.TryGetValue(row.SchemeCode, out var place)) Set(row, years, Value(row, years), place.Rank, place.Peers);
            }
        }

        var types = byType
            .OrderBy(t => t.Key, StringComparer.Ordinal)
            .Select(t => FundTypeFigures.Compute(t.Key, t.Value, asOf, nowUtc))
            .ToList();
        return (rows, types);
    }

    /// <summary>
    /// The CAGR from the first NAV on or after <paramref name="target"/> (within 7 days) to the NAV on
    /// <paramref name="asOf"/>; null when there is no such start, or when the series was cut at a jump after the
    /// target (<see cref="NavJumps"/>), so the period would span it.
    /// </summary>
    public static double? PeriodReturn(NavSeries series, DateOnly target, DateOnly asOf)
    {
        if (series.CutNote is not null && series.First > target) return null;
        if (series.OnOrAfter(target) is not { } start || start.Date >= asOf) return null;
        return FundAnalytics.Cagr(start.Value, start.Date, series[series.Count - 1].Value, asOf);
    }

    /// <summary>
    /// Each scheme's daily NAVs from a month before the longest period's anniversary (so a scheme with that history
    /// has a NAV on or before it), or from the worst fall's start when that is earlier, to <paramref name="asOf"/>,
    /// checked for jumps that are not market moves, <see cref="SeriesChunk"/> schemes a read.
    /// </summary>
    private async Task<Dictionary<int, NavCheck>> SeriesAsync(List<(int Code, bool Debt)> schemes, DateOnly asOf, CancellationToken ct)
    {
        var result = new Dictionary<int, NavCheck>();
        var tenYears = FundDates.YearsBefore(asOf, Years.Max()).AddDays(-31);
        var from = tenYears < FundTypeFigures.WorstFallFrom ? tenYears : FundTypeFigures.WorstFallFrom;
        var debt = schemes.ToDictionary(s => s.Code, s => s.Debt);
        foreach (var chunk in schemes.Select(s => s.Code).Chunk(SeriesChunk))
        {
            var navs = await NavsAsync(chunk.ToList(), from, asOf, ct);
            foreach (var scheme in navs.GroupBy(n => n.Code))
            {
                var series = new NavSeries(scheme.Select(n => new NavPoint(n.Date, (double)n.Nav)));
                result[scheme.Key] = NavJumps.Check(series, debt[scheme.Key]);
            }
        }

        return result;
    }

    /// <summary>
    /// The newest TER row in the <see cref="TerDays"/> days to <paramref name="asOf"/> for each name AMFI's
    /// disclosure gives to one scheme only; a name two TER schemes share has none (the report's rule).
    /// </summary>
    private async Task<Dictionary<string, MutualFundTer>> TersAsync(DateOnly asOf, CancellationToken ct)
    {
        var since = asOf.AddDays(-TerDays);
        var rows = await _db.MutualFundTers.AsNoTracking()
            .Where(t => t.Date <= asOf && t.Date >= since)
            .ToListAsync(ct);
        return rows
            .GroupBy(t => t.NameKey, StringComparer.Ordinal)
            .Where(g => g.Select(t => t.NsdlSchemeCode).Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(t => t.Date).First(), StringComparer.Ordinal);
    }

    private async Task<List<(int Code, DateOnly Date, decimal Nav)>> NavsAsync(List<int> codes, DateOnly from, DateOnly to, CancellationToken ct) =>
        (await _db.MutualFundNavs.AsNoTracking()
            .Where(n => n.Date >= from && n.Date <= to && codes.Contains(n.SchemeCode))
            .Select(n => new { n.SchemeCode, n.Date, n.Nav })
            .ToListAsync(ct))
        .Select(n => (n.SchemeCode, n.Date, n.Nav))
        .ToList();

    /// <summary>
    /// Competition ranking within each group, highest value first: 1, 2, 2, 4. Items without a value get no rank
    /// and do not count. Returns each ranked item's rank and its group's count.
    /// </summary>
    public static Dictionary<int, (int Rank, int Peers)> Rank(IEnumerable<(int Code, string Group, double? Value)> items)
    {
        var result = new Dictionary<int, (int Rank, int Peers)>();
        foreach (var group in items.Where(i => i.Value is not null).GroupBy(i => i.Group))
        {
            var values = group.Select(g => g.Value!.Value).ToList();
            foreach (var item in group)
                result[item.Code] = (1 + values.Count(v => v > item.Value!.Value), values.Count);
        }

        return result;
    }

    public static double? Value(MutualFundSchemeStats row, int years) => years switch
    {
        1 => row.Return1y,
        3 => row.Return3y,
        5 => row.Return5y,
        10 => row.Return10y,
        _ => null,
    };

    public static (int? Rank, int? Peers) Place(MutualFundSchemeStats row, int years) => years switch
    {
        1 => (row.Rank1y, row.Peers1y),
        3 => (row.Rank3y, row.Peers3y),
        5 => (row.Rank5y, row.Peers5y),
        10 => (row.Rank10y, row.Peers10y),
        _ => (null, null),
    };

    private static void Set(MutualFundSchemeStats row, int years, double? value, int? rank, int? peers)
    {
        switch (years)
        {
            case 1:
                (row.Return1y, row.Rank1y, row.Peers1y) = (value, rank, peers);
                break;
            case 3:
                (row.Return3y, row.Rank3y, row.Peers3y) = (value, rank, peers);
                break;
            case 5:
                (row.Return5y, row.Rank5y, row.Peers5y) = (value, rank, peers);
                break;
            case 10:
                (row.Return10y, row.Rank10y, row.Peers10y) = (value, rank, peers);
                break;
        }
    }
}
