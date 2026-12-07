using AlgoTrading.Contracts.MutualFunds;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AlgoTrading.Infrastructure.Services.MutualFunds;

/// <summary>
/// The fund explorer (GET api/MutualFunds/explore): every active growth and IDCW scheme, searched, filtered by
/// category, plan and option, and sorted by a column the reader picks: past returns over 1, 3, 5 and 10 years,
/// TER, volatility or name.
/// </summary>
/// <remarks>
/// <para>
/// The figures are the nightly ranking's (<see cref="MutualFundStatsJob"/>, <c>mf_scheme_stats</c>), so a page
/// computes nothing: the active schemes and the ranking are read once into memory (a few thousand rows) and kept for
/// <see cref="CacheFor"/>, and each request filters, sorts and pages that.
/// </para>
/// <para>
/// An IDCW option has no figures: its NAV falls by each payout, so the NAV's change is not what the holder earned.
/// The growth option of the same scheme carries them. Facts only: a sort is a column the reader chose, and a place
/// among peers is a rank by a stated past return, never a rating.
/// </para>
/// </remarks>
public sealed class MutualFundExplorer
{
    public const int MaxTake = 100;
    public const int DefaultTake = 50;
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    public static readonly IReadOnlyList<string> Sorts = ["name", "return1y", "return3y", "return5y", "return10y", "ter", "volatility"];

    public const string IdcwMissing =
        "An IDCW option's NAV falls by each payout, so its NAV change is not the return: the growth option of the same scheme shows the figures.";

    public const string NotRankedMissing =
        "Not in the nightly ranking: it ranks active growth-option schemes of a fund type with a NAV on the ranking's day.";

    private const string CacheKey = "mf-explorer-universe";

    private readonly TradingDbContext _db;
    private readonly IMemoryCache _cache;

    public MutualFundExplorer(TradingDbContext db, IMemoryCache cache)
    {
        _db = db;
        _cache = cache;
    }

    /// <summary>One scheme as the explorer holds it.</summary>
    public sealed record Entry(
        int SchemeCode,
        string SchemeName,
        string Amc,
        string? IsinGrowth,
        string? IsinReinvest,
        string Category,
        string CategoryKey,
        string Plan,
        string Option,
        decimal? LastNav,
        DateOnly? LastNavDate,
        MutualFundSchemeStats? Stats,
        string? TypeId = null,
        DateOnly? FirstNavDate = null,
        int? LockInYears = null);

    /// <summary>Everything the explorer serves from: the schemes and when the ranking ran.</summary>
    public sealed record Universe(IReadOnlyList<Entry> Entries, DateOnly? AsOf, DateTime? ComputedUtc, bool HasNewFigures);

    /// <summary>The explorer's question, as the controller read it.</summary>
    /// <remarks><paramref name="Type"/> is a fund type's id (<see cref="FundTypes"/>): one SEBI category however AMFI spells it.
    /// <paramref name="FullHistory"/> leaves out the schemes with too little history (<see cref="ShortHistory"/>).</remarks>
    public sealed record Query(string? Search, string? Category, string? Plan, string? Option, string Sort, bool Descending, int Skip, int Take,
        string? Type = null, bool FullHistory = false);

    /// <summary>
    /// A scheme with too little history for the explorer's figures: less than a year of stored NAVs to its latest, or a
    /// growth option the nightly ranking has no row for (no NAV on the ranking's day). An IDCW option with a year of NAVs
    /// is not one: it never has figures, and its row says why.
    /// </summary>
    public static bool ShortHistory(Entry e) =>
        e.FirstNavDate is not { } first || e.LastNavDate is not { } last || first > last.AddYears(-1)
        || (e.Option == MutualFundOptions.Growth && e.Stats is null);

    /// <summary>The page asked for.</summary>
    public async Task<MutualFundExploreResponse> ExploreAsync(Query query, CancellationToken ct)
    {
        var universe = await UniverseAsync(ct);
        return Page(universe, query);
    }

    /// <summary>Filters, sorts and pages the universe: the part with the rules, apart from the reads.</summary>
    public static MutualFundExploreResponse Page(Universe universe, Query query)
    {
        IEnumerable<Entry> matching = universe.Entries;

        string search = (query.Search ?? string.Empty).Trim();
        if (search.Length > 0)
        {
            bool code = int.TryParse(search, out int wanted);
            matching = matching.Where(e =>
                (code && e.SchemeCode == wanted)
                || string.Equals(e.IsinGrowth, search, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.IsinReinvest, search, StringComparison.OrdinalIgnoreCase)
                || e.SchemeName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || e.Amc.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query.Category)) matching = matching.Where(e => e.CategoryKey == query.Category);
        if (!string.IsNullOrWhiteSpace(query.Type)) matching = matching.Where(e => e.TypeId == query.Type);
        if (!string.IsNullOrWhiteSpace(query.Plan)) matching = matching.Where(e => e.Plan == query.Plan);
        if (!string.IsNullOrWhiteSpace(query.Option)) matching = matching.Where(e => e.Option == query.Option);

        var list = matching.ToList();
        int shortHistory = list.Count(ShortHistory);
        if (query.FullHistory) list = list.Where(e => !ShortHistory(e)).ToList();
        var sorted = Sort(list, query.Sort, query.Descending);

        var response = new MutualFundExploreResponse
        {
            AsOf = universe.AsOf,
            ComputedUtc = universe.ComputedUtc is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
            Total = list.Count,
            ShortHistory = shortHistory,
            ShortHistoryHidden = query.FullHistory,
            Skip = query.Skip,
            Take = query.Take,
            Sort = query.Sort,
            Dir = query.Descending ? "desc" : "asc",
            Rows = sorted.Skip(query.Skip).Take(query.Take).Select(Row).ToList(),
            Categories = universe.Entries
                .GroupBy(e => e.CategoryKey, StringComparer.Ordinal)
                .Select(g => new MutualFundExploreCategoryDto { Key = g.Key, Label = g.First().Category, Schemes = g.Count() })
                .OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Types = Types(universe.Entries),
        };

        response.Notes.Add(universe.AsOf is { } day
            ? $"Past returns to {FundAnalytics.Day(day)}, from AMFI's NAVs: 1 year is the plain return, longer periods are yearly rates (CAGR). They say what happened, not what will."
            : "The nightly ranking has not run yet: returns, volatility and TER appear after it.");
        if (universe.AsOf is not null && !universe.HasNewFigures)
            response.Notes.Add("10-year returns, volatility and TER are added by the nightly ranking after 23:45 IST; until it next runs they show as blank.");
        response.Notes.Add("Volatility is the annualised swing of daily NAV changes over 3 years (1 year for younger schemes): how much the NAV moved, not a forecast of risk.");
        response.Notes.Add("A one-day NAV change no market makes is not read as a return. A change by a power of ten is the unit's face value changing (₹10 to ₹1,000): the NAVs before it are scaled to match. Any other (the NAV ×1.5 or more, or halved or less, in a day; a debt fund's NAV up 10% or more) is not computed across, so a period spanning it is blank. The scheme's row says which.");
        response.Notes.Add("TER is the plan's total expense ratio from AMFI's disclosure, matched by the scheme's name; blank when no single match is found.");
        response.Notes.Add("Assets under management (AUM) are not collected yet, so they are neither shown nor sortable.");
        response.Notes.Add("A rank is the scheme's place by that period's past return among funds of the same type and plan; an index fund's, among those copying the same index. Sorting is a choice of column, not a recommendation.");
        return response;
    }

    /// <summary>
    /// The fund types among the schemes, in <see cref="FundTypes.All"/>'s order (four families), each with its scheme count
    /// and the category names AMFI files its schemes under.
    /// </summary>
    public static List<MutualFundExploreTypeDto> Types(IEnumerable<Entry> entries)
    {
        var byType = entries.Where(e => e.TypeId is not null).GroupBy(e => e.TypeId!, StringComparer.Ordinal).ToDictionary(g => g.Key, StringComparer.Ordinal);
        return FundTypes.All
            .Where(t => byType.ContainsKey(t.Id))
            .Select(t => new MutualFundExploreTypeDto
            {
                Id = t.Id,
                Name = t.Name,
                Family = t.Family,
                ForBeginners = t.ForBeginners,
                Schemes = byType[t.Id].Count(),
                AmfiNames = byType[t.Id].Select(e => e.Category).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            })
            .ToList();
    }

    private static IEnumerable<Entry> Sort(List<Entry> list, string sort, bool descending)
    {
        if (sort == "name")
        {
            return descending
                ? list.OrderByDescending(e => e.SchemeName, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.SchemeCode)
                : list.OrderBy(e => e.SchemeName, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.SchemeCode);
        }

        Func<Entry, double?> key = sort switch
        {
            "return1y" => e => e.Stats?.Return1y,
            "return3y" => e => e.Stats?.Return3y,
            "return5y" => e => e.Stats?.Return5y,
            "return10y" => e => e.Stats?.Return10y,
            "ter" => e => e.Stats?.TerPct,
            "volatility" => e => e.Stats?.Volatility,
            _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Not a sort the explorer knows."),
        };

        // A scheme without the figure comes last whichever way the column runs.
        var known = list.Where(e => key(e) is not null);
        var ordered = descending
            ? known.OrderByDescending(e => key(e)!.Value)
            : known.OrderBy(e => key(e)!.Value);
        return ordered
            .ThenBy(e => e.SchemeName, StringComparer.OrdinalIgnoreCase)
            .Concat(list.Where(e => key(e) is null).OrderBy(e => e.SchemeName, StringComparer.OrdinalIgnoreCase));
    }

    private static MutualFundExploreRowDto Row(Entry e)
    {
        var s = e.Stats;
        return new MutualFundExploreRowDto
        {
            SchemeCode = e.SchemeCode,
            SchemeName = e.SchemeName,
            Amc = e.Amc,
            Category = e.Category,
            CategoryKey = e.CategoryKey,
            TypeId = e.TypeId,
            LockInYears = e.LockInYears,
            Plan = e.Plan,
            Option = e.Option,
            LastNav = e.LastNav,
            LastNavDate = e.LastNavDate,
            Return1yPct = Pct(s?.Return1y),
            Return3yPct = Pct(s?.Return3y),
            Return5yPct = Pct(s?.Return5y),
            Return10yPct = Pct(s?.Return10y),
            Rank1y = s?.Rank1y,
            Peers1y = s?.Peers1y,
            Rank3y = s?.Rank3y,
            Peers3y = s?.Peers3y,
            Rank5y = s?.Rank5y,
            Peers5y = s?.Peers5y,
            Rank10y = s?.Rank10y,
            Peers10y = s?.Peers10y,
            VolatilityPct = Pct(s?.Volatility),
            VolatilityYears = s?.VolatilityYears,
            TerPct = s?.TerPct,
            TerDate = s?.TerDate,
            Missing = s is not null ? null : e.Option == MutualFundOptions.Idcw ? IdcwMissing : NotRankedMissing,
            NavNote = s?.NavNote,
        };
    }

    private static double? Pct(double? fraction) => fraction is { } f ? f * 100 : null;

    /// <summary>The active growth and IDCW schemes with the nightly ranking's figures, kept for <see cref="CacheFor"/>.</summary>
    public async Task<Universe> UniverseAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(CacheKey, out Universe? kept) && kept is not null) return kept;

        var schemes = await _db.MutualFundSchemes.AsNoTracking()
            .Where(s => s.IsActive && (s.Option == MutualFundOptions.Growth || s.Option == MutualFundOptions.Idcw))
            .Select(s => new { s.SchemeCode, s.SchemeName, s.Amc, s.IsinGrowth, s.IsinReinvest, s.Category, s.Plan, s.Option, s.LastNav, s.LastNavDate, s.FirstNavDate })
            .ToListAsync(ct);
        var stats = await _db.MutualFundSchemeStats.AsNoTracking().ToDictionaryAsync(s => s.SchemeCode, ct);

        var entries = schemes.Select(s =>
        {
            var category = MutualFundCategories.Parse(s.Category);
            string key = category.PeerKey ?? $"{category.Type}|{category.Name}".ToLowerInvariant();
            return new Entry(s.SchemeCode, s.SchemeName, s.Amc, s.IsinGrowth, s.IsinReinvest, category.PeerName, key, s.Plan, s.Option,
                s.LastNav, s.LastNavDate, stats.GetValueOrDefault(s.SchemeCode), FundTypes.Of(s.Category, s.SchemeName)?.Id, s.FirstNavDate,
                FundTypes.LockInYears(s.Category, s.SchemeName));
        }).ToList();

        var first = stats.Values.FirstOrDefault();
        var universe = new Universe(
            entries,
            first?.AsOfDate,
            first?.ComputedUtc,
            stats.Values.Any(s => s.VolatilityYears is not null || s.Return10y is not null || s.TerPct is not null));
        _cache.Set(CacheKey, universe, CacheFor);
        return universe;
    }
}
