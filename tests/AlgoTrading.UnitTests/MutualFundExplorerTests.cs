using System.Reflection;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Security;
using AlgoTrading.Contracts.MutualFunds;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services.MutualFunds;
using AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The fund explorer: the nightly ranking's added figures (10 years, volatility, TER) and the explorer's search,
/// filters, sorts and paging, and who may read it.
/// </summary>
public class MutualFundExplorerTests
{
    private static readonly DateOnly AsOf = new(2026, 10, 30);
    private const string LargeCap = "Open Ended Schemes(Equity Scheme - Large Cap Fund)";
    private const string Liquid = "Open Ended Schemes(Debt Scheme - Liquid Fund)";

    // ------------------------------------------------------------------ the ranking's new figures

    [Fact]
    public async Task The_ranking_adds_the_ten_year_return_the_report_s_volatility_and_the_plan_s_ter()
    {
        await using var db = MutualFundReportJobsTests.Db();
        void Scheme(int code, string name, string plan, DateOnly first) =>
            db.MutualFundSchemes.Add(new MutualFundScheme
            {
                SchemeCode = code, SchemeName = name, Amc = "AMC", Plan = plan, Option = "growth", Category = LargeCap,
                FirstNavDate = first, LastNavDate = AsOf, IsActive = true,
            });

        Scheme(1, "Steady Fund", "direct", new DateOnly(2015, 1, 1));
        Scheme(2, "Steady Fund", "regular", new DateOnly(2015, 1, 1));
        Scheme(3, "Twin Name Fund", "direct", new DateOnly(2015, 1, 1));

        // Daily NAVs for a little over three years, a small zig-zag so the swing is known; the 10-year anniversary and
        // the day itself for the 10-year return.
        var navs = new List<NavPoint>();
        double nav = 100;
        int i = 0;
        for (var d = FundDates.YearsBefore(AsOf, 3).AddDays(-40); d <= AsOf; d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            nav *= i++ % 2 == 0 ? 1.004 : 0.997;
            navs.Add(new NavPoint(d, Math.Round(nav, 4)));
        }

        foreach (int code in new[] { 1, 2, 3 })
        {
            foreach (var p in navs) db.MutualFundNavs.Add(new MutualFundNav { SchemeCode = code, Date = p.Date, Nav = (decimal)p.Value });
            db.MutualFundNavs.Add(new MutualFundNav { SchemeCode = code, Date = FundDates.YearsBefore(AsOf, 10), Nav = 50m });
        }

        // AMFI's TER for the steady fund (both plans in one row), and two TER schemes sharing the twin name.
        void Ter(string nsdl, string name, DateOnly date, decimal regular, decimal direct) =>
            db.MutualFundTers.Add(new MutualFundTer
            {
                NsdlSchemeCode = nsdl, Date = date, SchemeName = name, NameKey = MutualFundNames.Key(name),
                SchemeType = "Open Ended", Category = "Large Cap Fund", RegularTer = regular, DirectTer = direct,
            });
        Ter("A/1", "Steady Fund", AsOf.AddDays(-60), 2.10m, 1.10m); // too old: outside 45 days
        Ter("A/1", "Steady Fund", AsOf.AddDays(-3), 1.95m, 0.95m);
        Ter("B/1", "Twin Name Fund", AsOf.AddDays(-2), 1.5m, 0.5m);
        Ter("B/2", "Twin Name Fund", AsOf.AddDays(-2), 1.6m, 0.6m);
        await db.SaveChangesAsync();

        var rows = await new MutualFundStatsJob(db, NullLogger<MutualFundStatsJob>.Instance).ComputeAsync(AsOf, DateTime.UtcNow, default);

        var direct = rows.Single(r => r.SchemeCode == 1);
        double endNav = navs[^1].Value;
        Assert.Equal(FundAnalytics.Cagr(50, FundDates.YearsBefore(AsOf, 10), endNav, AsOf), direct.Return10y!.Value, 9);
        // Schemes 1 and 3 are the direct plan's peers, with equal returns: they share the first place.
        Assert.Equal((1, 2), (direct.Rank10y, direct.Peers10y));

        // The report's volatility on the same NAVs.
        var expected = FundAnalytics.Volatility(new NavSeries(navs), null)!;
        Assert.Equal(3, direct.VolatilityYears);
        Assert.Equal(expected.Annualised, direct.Volatility!.Value, 10);

        // Each plan reads its own column of the newest TER row within 45 days.
        Assert.Equal((0.95, AsOf.AddDays(-3)), (direct.TerPct!.Value, direct.TerDate!.Value));
        var regular = rows.Single(r => r.SchemeCode == 2);
        Assert.Equal(1.95, regular.TerPct!.Value, 9);

        // A name two TER schemes share is no one's TER.
        Assert.Null(rows.Single(r => r.SchemeCode == 3).TerPct);
    }

    // ------------------------------------------------------------------ the explorer's rules

    private static MutualFundSchemeStats Stats(int code, double? r1 = null, double? r3 = null, double? r10 = null, double? vol = null, double? ter = null) => new()
    {
        SchemeCode = code, AsOfDate = AsOf, PeerKey = "open ended|equity scheme - large cap fund", Plan = "direct",
        Return1y = r1, Return3y = r3, Return10y = r10, Volatility = vol, VolatilityYears = vol is null ? null : 3, TerPct = ter,
        ComputedUtc = new DateTime(2026, 10, 30, 18, 8, 0, DateTimeKind.Utc),
    };

    private static MutualFundExplorer.Entry Entry(int code, string name, string plan = "direct", string option = "growth",
        string category = LargeCap, MutualFundSchemeStats? stats = null, string amc = "Alpha AMC", DateOnly? first = null)
    {
        var parsed = MutualFundCategories.Parse(category);
        return new MutualFundExplorer.Entry(code, name, amc, $"INF{code:D9}", null, parsed.PeerName, parsed.PeerKey!, plan, option, 10m, AsOf, stats,
            FundTypes.Of(category, name)?.Id, first ?? new DateOnly(2015, 1, 1));
    }

    private static MutualFundExplorer.Universe Universe(bool hasNewFigures = true) => new(
        [
            Entry(1, "Alpha Large Cap - Direct - Growth", stats: Stats(1, r1: 0.12, r3: 0.15, r10: 0.13, vol: 0.14, ter: 0.9)),
            Entry(2, "Beta Large Cap - Direct - Growth", stats: Stats(2, r1: 0.20, r3: 0.11, vol: 0.18, ter: 0.5), amc: "Beta AMC"),
            Entry(3, "Gamma Large Cap - Direct - Growth", stats: Stats(3, r1: 0.05)),
            Entry(4, "Alpha Large Cap - Direct - IDCW", option: "idcw"),
            Entry(5, "Alpha Large Cap - Regular - Growth", plan: "regular", stats: Stats(5, r1: 0.11, r3: 0.14)),
            Entry(6, "Alpha Liquid - Direct - Growth", category: Liquid, stats: Stats(6, r1: 0.07, r3: 0.065, vol: 0.004, ter: 0.2)),
        ],
        AsOf, new DateTime(2026, 10, 30, 18, 8, 0, DateTimeKind.Utc), hasNewFigures);

    private static MutualFundExplorer.Query Ask(string sort = "name", bool descending = false, string? search = null, string? category = null,
        string? plan = null, string? option = null, int skip = 0, int take = 50, string? type = null, bool fullHistory = false) =>
        new(search, category, plan, option, sort, descending, skip, take, type, fullHistory);

    [Fact]
    public void Full_history_leaves_out_young_and_unranked_growth_schemes_and_counts_them_either_way()
    {
        var universe = new MutualFundExplorer.Universe(
            [
                Entry(1, "Old Fund - Direct - Growth", stats: Stats(1, r1: 0.1)),
                Entry(2, "Young Fund - Direct - Growth", stats: Stats(2), first: AsOf.AddMonths(-6)),
                Entry(3, "Stale Fund - Direct - Growth"),                                   // a year of NAVs, not in the ranking
                Entry(4, "Old Fund - Direct - IDCW", option: "idcw"),                      // never has figures, and says why
                Entry(5, "Young Fund - Direct - IDCW", option: "idcw", first: AsOf.AddMonths(-6)),
                Entry(6, "Exactly A Year - Direct - Growth", stats: Stats(6, r1: 0.05), first: AsOf.AddYears(-1)),
            ],
            AsOf, new DateTime(2026, 10, 30, 18, 8, 0, DateTimeKind.Utc), true);

        var all = MutualFundExplorer.Page(universe, Ask());
        Assert.Equal(6, all.Total);
        Assert.Equal(3, all.ShortHistory);
        Assert.False(all.ShortHistoryHidden);

        var full = MutualFundExplorer.Page(universe, Ask(fullHistory: true));
        Assert.Equal([1, 4, 6], full.Rows.Select(r => r.SchemeCode).Order());
        Assert.Equal(3, full.Total);
        Assert.Equal(3, full.ShortHistory);
        Assert.True(full.ShortHistoryHidden);
    }

    [Fact]
    public void A_return_sort_puts_schemes_without_the_figure_last_whichever_way_it_runs()
    {
        var down = MutualFundExplorer.Page(Universe(), Ask("return3y", descending: true));
        Assert.Equal([1, 5, 2, 6, 4, 3], down.Rows.Select(r => r.SchemeCode));
        var up = MutualFundExplorer.Page(Universe(), Ask("return3y"));
        Assert.Equal([6, 2, 5, 1, 4, 3], up.Rows.Select(r => r.SchemeCode));
        Assert.Equal(15, down.Rows[0].Return3yPct!.Value, 9);
    }

    [Fact]
    public void Ter_and_volatility_sort_lowest_first_and_name_alphabetically()
    {
        Assert.Equal([6, 2, 1], MutualFundExplorer.Page(Universe(), Ask("ter")).Rows.Take(3).Select(r => r.SchemeCode));
        Assert.Equal([6, 1, 2], MutualFundExplorer.Page(Universe(), Ask("volatility")).Rows.Take(3).Select(r => r.SchemeCode));
        Assert.Equal([1, 4, 5, 6, 2, 3], MutualFundExplorer.Page(Universe(), Ask()).Rows.Select(r => r.SchemeCode));
    }

    [Fact]
    public void The_filters_narrow_by_category_plan_option_and_a_search_of_name_amc_code_or_isin()
    {
        var liquidKey = MutualFundCategories.Parse(Liquid).PeerKey!;
        Assert.Equal([6], MutualFundExplorer.Page(Universe(), Ask(category: liquidKey)).Rows.Select(r => r.SchemeCode));
        Assert.Equal([5], MutualFundExplorer.Page(Universe(), Ask(plan: "regular")).Rows.Select(r => r.SchemeCode));
        Assert.Equal([4], MutualFundExplorer.Page(Universe(), Ask(option: "idcw")).Rows.Select(r => r.SchemeCode));
        Assert.Equal([2], MutualFundExplorer.Page(Universe(), Ask(search: "beta amc")).Rows.Select(r => r.SchemeCode));
        Assert.Equal([3], MutualFundExplorer.Page(Universe(), Ask(search: "3")).Rows.Select(r => r.SchemeCode));
        Assert.Equal([5], MutualFundExplorer.Page(Universe(), Ask(search: "inf000000005")).Rows.Select(r => r.SchemeCode));
        Assert.Equal(5, MutualFundExplorer.Page(Universe(), Ask(search: "large cap")).Total);
    }

    [Fact]
    public void The_type_filter_reads_both_amfi_spellings_as_one_type_and_lists_the_types_in_family_order()
    {
        const string renamedLiquid = "Open Ended Schemes(Income/Debt Oriented Schemes - Liquid Fund)";
        var universe = Universe();
        universe = universe with
        {
            Entries = [.. universe.Entries, Entry(7, "Delta Liquid - Direct - Growth", category: renamedLiquid, stats: Stats(7, r1: 0.068))],
        };

        var liquid = MutualFundExplorer.Page(universe, Ask(type: "liquid"));
        Assert.Equal([6, 7], liquid.Rows.Select(r => r.SchemeCode));
        Assert.All(liquid.Rows, r => Assert.Equal("liquid", r.TypeId));
        Assert.Equal(5, MutualFundExplorer.Page(universe, Ask(type: "large-cap")).Total);
        Assert.Empty(MutualFundExplorer.Page(universe, Ask(type: "small-cap")).Rows);

        // Every type with schemes, debt before equity, with the AMFI names its schemes are filed under.
        var types = liquid.Types;
        Assert.Equal(["liquid", "large-cap"], types.Select(t => t.Id));
        Assert.Equal((2, "debt"), (types[0].Schemes, types[0].Family));
        Assert.Equal(2, types[0].AmfiNames.Count);
        Assert.Contains(types[0].AmfiNames, n => n.Contains("Income/Debt Oriented Schemes - Liquid Fund", StringComparison.Ordinal));
        Assert.Equal(5, types[1].Schemes);
    }

    [Fact]
    public async Task An_unknown_type_is_refused()
    {
        await using var db = MutualFundReportJobsTests.Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = MutualFundControllerFor(new MutualFundExplorer(db, cache));
        var answer = await controller.Explore(null, null, null, null, null, null, 0, 50, "best-funds", default);
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(answer.Result);
    }

    [Fact]
    public void A_page_is_cut_after_sorting_and_the_categories_count_every_active_scheme()
    {
        var page = MutualFundExplorer.Page(Universe(), Ask("return1y", descending: true, skip: 1, take: 2));
        Assert.Equal(6, page.Total);
        Assert.Equal([1, 5], page.Rows.Select(r => r.SchemeCode));
        Assert.Equal("desc", page.Dir);
        Assert.Equal(2, page.Categories.Count);
        Assert.Equal(5, page.Categories.Single(c => c.Label.StartsWith("Equity", StringComparison.Ordinal)).Schemes);
    }

    [Fact]
    public void An_idcw_option_has_no_figures_and_says_why_and_the_notes_say_the_returns_are_past()
    {
        var page = MutualFundExplorer.Page(Universe(), Ask());
        var idcw = page.Rows.Single(r => r.SchemeCode == 4);
        Assert.Null(idcw.Return1yPct);
        Assert.Equal(MutualFundExplorer.IdcwMissing, idcw.Missing);
        Assert.Null(page.Rows.Single(r => r.SchemeCode == 1).Missing);
        Assert.Contains(page.Notes, n => n.StartsWith("Past returns to 30 Oct 2026", StringComparison.Ordinal));
        Assert.Contains(page.Notes, n => n.Contains("AUM", StringComparison.Ordinal));
        Assert.DoesNotContain(page.Notes, n => n.Contains("23:45", StringComparison.Ordinal));
        Assert.Contains(MutualFundExplorer.Page(Universe(hasNewFigures: false), Ask()).Notes, n => n.Contains("23:45", StringComparison.Ordinal));

        // Facts only: no rating or advice words anywhere in what the explorer writes.
        string words = string.Join(' ', page.Notes.Append(MutualFundExplorer.IdcwMissing).Append(MutualFundExplorer.NotRankedMissing)).ToLowerInvariant();
        foreach (string advice in new[] { "best", "recommended", "top pick", "buy", "star", "rating" })
            Assert.DoesNotContain(advice, words);
    }

    [Fact]
    public async Task The_universe_reads_active_growth_and_idcw_schemes_with_their_figures_and_keeps_them()
    {
        await using var db = MutualFundReportJobsTests.Db();
        void Scheme(int code, string option, bool active = true) => db.MutualFundSchemes.Add(new MutualFundScheme
        {
            SchemeCode = code, SchemeName = $"Fund {code}", Amc = "AMC", Plan = "direct", Option = option, Category = LargeCap,
            FirstNavDate = new DateOnly(2020, 1, 1), LastNavDate = AsOf, LastNav = 12.5m, IsActive = active,
        });
        Scheme(1, "growth");
        Scheme(2, "idcw");
        Scheme(3, "growth", active: false);
        Scheme(4, "other");
        db.MutualFundSchemeStats.Add(Stats(1, r1: 0.1));
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var explorer = new MutualFundExplorer(db, cache);
        var universe = await explorer.UniverseAsync(default);
        Assert.Equal([1, 2], universe.Entries.Select(e => e.SchemeCode).OrderBy(c => c));
        Assert.Equal(AsOf, universe.AsOf);
        Assert.False(universe.HasNewFigures);

        // Kept: a scheme added now is not read until the cache lapses.
        Scheme(5, "growth");
        await db.SaveChangesAsync();
        Assert.Same(universe, await explorer.UniverseAsync(default));
    }

    // ------------------------------------------------------------------ who reads it

    [Fact]
    public void Every_signed_in_person_reads_mutual_funds_and_only_the_jobs_stay_with_admins()
    {
        var controller = typeof(MutualFundsController);
        Assert.Null(controller.GetCustomAttribute<RequireModuleAttribute>());
        Assert.NotNull(controller.GetCustomAttribute<AuthorizeAttribute>());

        var adminOnly = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Policy == AuthorizationPolicies.AdminOnly))
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal);
        Assert.Equal(
            new[] { nameof(MutualFundsController.Check), nameof(MutualFundsController.PauseBackfill), nameof(MutualFundsController.RunJob), nameof(MutualFundsController.StartBackfill), nameof(MutualFundsController.Sync) },
            adminOnly);
    }

    [Theory]
    [InlineData("rating", null, null, null)]
    [InlineData(null, "up", null, null)]
    [InlineData(null, null, "both", null)]
    [InlineData(null, null, null, "dividend")]
    public async Task The_explorer_refuses_a_sort_direction_plan_or_option_it_does_not_know(string? sort, string? dir, string? plan, string? option)
    {
        await using var db = MutualFundReportJobsTests.Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = MutualFundControllerFor(new MutualFundExplorer(db, cache));
        var answer = await controller.Explore(null, null, plan, option, sort, dir, 0, 50, default);
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(answer.Result);
    }

    [Fact]
    public async Task A_return_reads_highest_first_unless_turned_round()
    {
        await using var db = MutualFundReportJobsTests.Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = MutualFundControllerFor(new MutualFundExplorer(db, cache));
        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>((await controller.Explore(null, null, null, null, "return5y", null, 0, 10, default)).Result);
        Assert.Equal("desc", Assert.IsType<MutualFundExploreResponse>(ok.Value).Dir);
        ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>((await controller.Explore(null, null, null, null, "ter", null, 0, 10, default)).Result);
        Assert.Equal("asc", Assert.IsType<MutualFundExploreResponse>(ok.Value).Dir);
    }

    /// <summary>The controller with only the explorer it needs: Explore touches none of the other services.</summary>
    private static MutualFundsController MutualFundControllerFor(MutualFundExplorer explorer) =>
        new(null!, null!, null!, null!, null!, null!, null!, null!, explorer, null!);
}
