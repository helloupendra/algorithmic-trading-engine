using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services.MutualFunds;
using AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlgoTrading.UnitTests;

/// <summary>
/// Fund types for people new to funds (8 Dec 2026): one canonical category however AMFI spells it, index funds split by
/// the index they track, the type's past figures, and the fixed rule a type's funds are listed by.
/// </summary>
public sealed class MutualFundTypesTests
{
    /// <summary>Every category line stored in mf_schemes on 7 Dec 2026 (select distinct "Category"), active or not.</summary>
    public static readonly string[] StoredCategories =
    [
        "Close Ended Schemes(Balanced)",
        "Close Ended Schemes(ELSS)",
        "Close Ended Schemes(Fund of Funds - Domestic)",
        "Close Ended Schemes(Growth)",
        "Close Ended Schemes(Income)",
        "Close Ended Schemes(Income/Debt Oriented Schemes - Fixed Term Plan)",
        "Close Ended Schemes(Income/Debt Oriented Schemes - Other Debt Scheme)",
        "Close Ended Schemes(Money Market)",
        "Interval Fund Schemes(Growth)",
        "Interval Fund Schemes(Income)",
        "Open Ended Schemes(Balanced)",
        "Open Ended Schemes(Children’s Fund - Childrens' Fund)",
        "Open Ended Schemes(Debt Scheme - Banking and PSU Fund)",
        "Open Ended Schemes(Debt Scheme - Corporate Bond Fund)",
        "Open Ended Schemes(Debt Scheme - Credit Risk Fund)",
        "Open Ended Schemes(Debt Scheme - Dynamic Bond)",
        "Open Ended Schemes(Debt Scheme - Floater Fund)",
        "Open Ended Schemes(Debt Scheme - Gilt Fund)",
        "Open Ended Schemes(Debt Scheme - Liquid Fund)",
        "Open Ended Schemes(Debt Scheme - Long Duration Fund)",
        "Open Ended Schemes(Debt Scheme - Low Duration Fund)",
        "Open Ended Schemes(Debt Scheme - Medium Duration Fund)",
        "Open Ended Schemes(Debt Scheme - Medium to Long Duration Fund)",
        "Open Ended Schemes(Debt Scheme - Money Market Fund)",
        "Open Ended Schemes(Debt Scheme - Overnight Fund)",
        "Open Ended Schemes(Debt Scheme - Short Duration Fund)",
        "Open Ended Schemes(Debt Scheme - Ultra Short Duration Fund)",
        "Open Ended Schemes(ELSS)",
        "Open Ended Schemes(Equity Scheme - Contra Fund)",
        "Open Ended Schemes(Equity Scheme - Dividend Yield Fund)",
        "Open Ended Schemes(Equity Scheme - ELSS)",
        "Open Ended Schemes(Equity Scheme - Flexi Cap Fund)",
        "Open Ended Schemes(Equity Scheme - Focused Fund)",
        "Open Ended Schemes(Equity Scheme - Large & Mid Cap Fund)",
        "Open Ended Schemes(Equity Scheme - Large Cap Fund)",
        "Open Ended Schemes(Equity Scheme - Mid Cap Fund)",
        "Open Ended Schemes(Equity Scheme - Multi Cap Fund)",
        "Open Ended Schemes(Equity Scheme - Sectoral/ Thematic)",
        "Open Ended Schemes(Equity Scheme - Small Cap Fund)",
        "Open Ended Schemes(Equity Scheme - Value Fund)",
        "Open Ended Schemes(Equity Schemes - Contra Fund)",
        "Open Ended Schemes(Equity Schemes - Dividend Yield Fund)",
        "Open Ended Schemes(Equity Schemes - ELSS- Tax Saver Fund)",
        "Open Ended Schemes(Equity Schemes - Flexi Cap Fund)",
        "Open Ended Schemes(Equity Schemes - Focused Fund)",
        "Open Ended Schemes(Equity Schemes - Large & Mid Cap Fund)",
        "Open Ended Schemes(Equity Schemes - Large Cap Fund)",
        "Open Ended Schemes(Equity Schemes - Mid Cap Fund)",
        "Open Ended Schemes(Equity Schemes - Multi Cap Fund)",
        "Open Ended Schemes(Equity Schemes - Sectoral Fund)",
        "Open Ended Schemes(Equity Schemes - Small Cap Fund)",
        "Open Ended Schemes(Equity Schemes - Thematic Fund)",
        "Open Ended Schemes(Equity Schemes - Value Fund)",
        "Open Ended Schemes(Exchange Traded Funds (ETFs) - Debt ETF)",
        "Open Ended Schemes(Exchange Traded Funds (ETFs) - ETFs investing overseas)",
        "Open Ended Schemes(Exchange Traded Funds (ETFs) - Equity ETF)",
        "Open Ended Schemes(Exchange Traded Funds (ETFs) - Gold ETF)",
        "Open Ended Schemes(Exchange Traded Funds (ETFs) - Hybrid ETF)",
        "Open Ended Schemes(Exchange Traded Funds (ETFs) - Other ETF)",
        "Open Ended Schemes(Exchange Traded Funds (ETFs) - Silver ETF)",
        "Open Ended Schemes(Floating Rate)",
        "Open Ended Schemes(Fund of Funds - Domestic)",
        "Open Ended Schemes(Fund of Funds - Overseas)",
        "Open Ended Schemes(Fund of Funds Scheme (Domestic) - Fund of Funds Scheme(Domestic))",
        "Open Ended Schemes(GOLD ETFs)",
        "Open Ended Schemes(Gilt)",
        "Open Ended Schemes(Growth)",
        "Open Ended Schemes(Hybrid Scheme - Aggressive Hybrid Fund)",
        "Open Ended Schemes(Hybrid Scheme - Arbitrage Fund)",
        "Open Ended Schemes(Hybrid Scheme - Balanced Hybrid Fund)",
        "Open Ended Schemes(Hybrid Scheme - Conservative Hybrid Fund)",
        "Open Ended Schemes(Hybrid Scheme - Dynamic Asset Allocation or Balanced Advantage)",
        "Open Ended Schemes(Hybrid Scheme - Equity Savings)",
        "Open Ended Schemes(Hybrid Scheme - Multi Asset Allocation)",
        "Open Ended Schemes(Hybrid Schemes - Aggressive Hybrid Fund)",
        "Open Ended Schemes(Hybrid Schemes - Arbitrage Fund)",
        "Open Ended Schemes(Hybrid Schemes - Balanced Advantage Fund/ Dynamic Asset Allocation)",
        "Open Ended Schemes(Hybrid Schemes - Balanced Hybrid Fund)",
        "Open Ended Schemes(Hybrid Schemes - Conservative Hybrid Fund)",
        "Open Ended Schemes(Hybrid Schemes - Equity Savings Fund)",
        "Open Ended Schemes(Hybrid Schemes - Multi Asset Allocation Fund)",
        "Open Ended Schemes(Income)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - 10-year Constant Maturity Gilt Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Banking and PSU Debt Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Corporate Bond Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Credit Risk Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Dynamic Term Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Floating Interest Rates Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Gilt Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Liquid Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Long Term Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Medium Term Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Medium to Long Term Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Money Market Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Overnight Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Sectoral Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Short Term Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Ultra Short Term Fund)",
        "Open Ended Schemes(Income/Debt Oriented Schemes - Ultra Short to Short Term Fund)",
        "Open Ended Schemes(Index Funds - Debt Funds)",
        "Open Ended Schemes(Index Funds - Equity Funds)",
        "Open Ended Schemes(Index Funds - Hybrid Fund)",
        "Open Ended Schemes(Life Cycle Funds - Life Cycle Fund with Maturity of 10 Years)",
        "Open Ended Schemes(Life Cycle Funds - Life Cycle Fund with Maturity of 15 Years)",
        "Open Ended Schemes(Life Cycle Funds - Life Cycle Fund with Maturity of 30 Years)",
        "Open Ended Schemes(Life Cycle Funds - Life Cycle Fund with Maturity of 5 Years)",
        "Open Ended Schemes(Liquid)",
        "Open Ended Schemes(Money Market)",
        "Open Ended Schemes(Other ETFs)",
        "Open Ended Schemes(Other Scheme - FoF Domestic)",
        "Open Ended Schemes(Other Scheme - FoF Overseas)",
        "Open Ended Schemes(Other Scheme - Gold ETF)",
        "Open Ended Schemes(Other Scheme - Index Funds)",
        "Open Ended Schemes(Other Scheme - Other ETFs)",
        "Open Ended Schemes(Overseas Fund of Funds - Fund of Funds investing overseas)",
        "Open Ended Schemes(Solution Oriented Scheme - Children’s Fund)",
        "Open Ended Schemes(Solution Oriented Scheme - Retirement Fund)",
        "Open Ended Schemes(Solution Oriented Schemes ** - Retirement Fund)",
    ];

    public static TheoryData<string> Stored()
    {
        var data = new TheoryData<string>();
        foreach (var c in StoredCategories) data.Add(c);
        return data;
    }

    [Theory]
    [MemberData(nameof(Stored))]
    public void Every_category_stored_has_a_type(string category)
    {
        // An index fund's or an ETF's name splits it further; any name gives it a type.
        Assert.NotNull(FundTypes.Of(category, "Some Fund"));
    }

    [Theory]
    [InlineData("Open Ended Schemes(Equity Scheme - Mid Cap Fund)", "Open Ended Schemes(Equity Schemes - Mid Cap Fund)", "mid-cap")]
    [InlineData("Open Ended Schemes(Debt Scheme - Liquid Fund)", "Open Ended Schemes(Income/Debt Oriented Schemes - Liquid Fund)", "liquid")]
    [InlineData("Open Ended Schemes(Debt Scheme - Short Duration Fund)", "Open Ended Schemes(Income/Debt Oriented Schemes - Short Term Fund)", "short-duration")]
    [InlineData("Open Ended Schemes(Debt Scheme - Floater Fund)", "Open Ended Schemes(Income/Debt Oriented Schemes - Floating Interest Rates Fund)", "floater")]
    [InlineData("Open Ended Schemes(Debt Scheme - Medium Duration Fund)", "Open Ended Schemes(Income/Debt Oriented Schemes - Medium Term Fund)", "medium-duration")]
    [InlineData("Open Ended Schemes(Debt Scheme - Dynamic Bond)", "Open Ended Schemes(Income/Debt Oriented Schemes - Dynamic Term Fund)", "dynamic-bond")]
    [InlineData("Open Ended Schemes(Debt Scheme - Long Duration Fund)", "Open Ended Schemes(Income/Debt Oriented Schemes - Long Term Fund)", "long-duration")]
    [InlineData("Open Ended Schemes(Debt Scheme - Low Duration Fund)", "Open Ended Schemes(Income/Debt Oriented Schemes - Ultra Short to Short Term Fund)", "low-duration")]
    [InlineData("Open Ended Schemes(Equity Schemes - Sectoral Fund)", "Open Ended Schemes(Equity Schemes - Thematic Fund)", "sectoral-thematic")]
    [InlineData("Open Ended Schemes(Equity Scheme - Sectoral/ Thematic)", "Open Ended Schemes(Equity Schemes - Sectoral Fund)", "sectoral-thematic")]
    [InlineData("Open Ended Schemes(Hybrid Scheme - Dynamic Asset Allocation or Balanced Advantage)",
        "Open Ended Schemes(Hybrid Schemes - Balanced Advantage Fund/ Dynamic Asset Allocation)", "balanced-advantage")]
    [InlineData("Open Ended Schemes(Hybrid Scheme - Conservative Hybrid Fund)", "Open Ended Schemes(Hybrid Schemes - Conservative Hybrid Fund)", "conservative-hybrid")]
    [InlineData("Open Ended Schemes(Equity Scheme - ELSS)", "Open Ended Schemes(Equity Schemes - ELSS- Tax Saver Fund)", "elss")]
    [InlineData("Open Ended Schemes(Solution Oriented Scheme - Retirement Fund)", "Open Ended Schemes(Solution Oriented Schemes ** - Retirement Fund)", "retirement")]
    [InlineData("Open Ended Schemes(Solution Oriented Scheme - Children’s Fund)", "Open Ended Schemes(Children’s Fund - Childrens' Fund)", "children")]
    public void Old_and_new_amfi_names_of_one_category_are_one_type(string old, string renamed, string id)
    {
        Assert.Equal(id, FundTypes.Of(old, "Some Fund")?.Id);
        Assert.Equal(id, FundTypes.Of(renamed, "Some Fund")?.Id);
    }

    [Theory]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "UTI Nifty 50 Index Fund", FundTypes.Nifty50Index)]
    [InlineData("Open Ended Schemes(Index Funds - Equity Funds)", "Axis Nifty 50 Index Fund", FundTypes.Nifty50Index)]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "Nippon India Index Fund - Nifty 50 Plan", FundTypes.Nifty50Index)]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "HDFC NIFTY50 Index Fund", FundTypes.Nifty50Index)]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "ICICI Prudential Nifty Next 50 Index Fund", "index-equity")]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "Motilal Oswal Nifty 500 Index Fund", "index-equity")]
    [InlineData("Open Ended Schemes(Index Funds - Equity Funds)", "Axis Nifty500 Momentum 50 Index Fund", "index-equity")]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "HDFC Nifty G-Sec Jun 2027 Index Fund", "index-debt")]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "BANDHAN CRISIL IBX GILT APRIL 2028 INDEX FUND", "index-debt")]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "Kotak Nifty SDL Plus AAA PSU Bond Jul 2028 60 - 40 Index Fund", "index-debt")]
    [InlineData("Open Ended Schemes(Index Funds - Debt Funds)", "Any Fund", "index-debt")]
    [InlineData("Open Ended Schemes(Other Scheme - Other ETFs)", "Nippon India ETF Nifty 1D Rate Liquid BeES", "etf-debt")]
    [InlineData("Open Ended Schemes(Other Scheme - Other ETFs)", "Nippon India ETF Nifty 50 BeES", "etf-equity")]
    [InlineData("Open Ended Schemes(Other Scheme - Other ETFs)", "Bandhan Silver ETF", "etf-silver")]
    [InlineData("Open Ended Schemes(Other ETFs)", "Some Gold ETF", "etf-gold")]
    public void Index_funds_split_three_ways_by_the_index_they_track(string category, string name, string id) =>
        Assert.Equal(id, FundTypes.Of(category, name)?.Id);

    [Theory]
    [InlineData("UTI Nifty 50 Index Fund", true)]
    [InlineData("SBI Nifty50 Index Fund", true)]
    [InlineData("Franklin India NSE Nifty 50 Index Fund", true)]
    [InlineData("UTI Nifty Next 50 Index Fund", false)]
    [InlineData("DSP Nifty 50 Equal Weight Index Fund", false)]
    [InlineData("HDFC NIFTY50 Equal Weight Index Fund", false)]
    [InlineData("ICICI Prudential Nifty50 Value 20 Index Fund", false)]
    [InlineData("Nippon India Nifty 50 Value 20 Index Fund", false)]
    [InlineData("Kotak Nifty 50 Quality Index Fund", false)]
    [InlineData("Some Nifty 50 Alpha Index Fund", false)]
    [InlineData("Some Nifty 50 Low Volatility Index Fund", false)]
    [InlineData("Some Nifty 50 Momentum Index Fund", false)]
    [InlineData("Some Nifty 50 Enhanced Index Fund", false)]
    [InlineData("Some Nifty 50 Shariah Index Fund", false)]
    [InlineData("Some Nifty 50 Arbitrage Index Fund", false)]
    [InlineData("Axis Nifty 500 Index Fund", false)]
    [InlineData("HDFC NIFTY500 Multicap 50:25:25 Index Fund", false)]
    public void The_nifty_50_filter_keeps_the_plain_index_only(string name, bool nifty50) =>
        Assert.Equal(nifty50, FundTypes.TracksNifty50(name));

    [Theory]
    [InlineData("Close Ended Schemes(Income)", "close-ended")]
    [InlineData("Close Ended Schemes(ELSS)", "close-ended")]
    [InlineData("Interval Fund Schemes(Income)", "interval")]
    [InlineData("Open Ended Schemes(Life Cycle Funds - Life Cycle Fund with Maturity of 10 Years)", "life-cycle")]
    public void Close_ended_interval_and_life_cycle_schemes_are_not_for_beginners(string category, string id)
    {
        var type = FundTypes.Of(category, "Some Fund");
        Assert.Equal(id, type?.Id);
        Assert.False(type!.ForBeginners);
    }

    [Fact]
    public void The_console_describes_every_type_in_plain_words()
    {
        // web/src/lib/fundTypes.ts keys its words by type id; a type added here without words would show SEBI's name only.
        string words = File.ReadAllText(Path.Combine(PortfolioTestKit.RepoRoot(), "web", "src", "lib", "fundTypes.ts"));
        var missing = FundTypes.All.Select(t => t.Id)
            .Where(id => !words.Contains($"\n  {Key(id)}: {{", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(missing);

        // A plain identifier is written bare, one with a dash in quotes: liquid, 'index-nifty-50'.
        static string Key(string id) => id.Contains('-', StringComparison.Ordinal) ? $"'{id}'" : id;
    }

    [Fact]
    public void Every_type_id_is_unique_and_every_family_is_one_of_four()
    {
        Assert.Equal(FundTypes.All.Count, FundTypes.All.Select(t => t.Id).Distinct().Count());
        Assert.All(FundTypes.All, t => Assert.Contains(t.Family, new[] { "debt", "hybrid", "equity", "other" }));
    }

    // ---------- the list rule ----------

    private static readonly DateOnly AsOf = new(2026, 12, 7);

    private static MutualFundTypesService.Candidate Fund(int code, string name, double? ter, string plan = "direct", string option = "growth",
        int ageYears = 10) =>
        new(code, name, "AMC", plan, option, AsOf.AddYears(-ageYears), ter, AsOf, 0.1);

    [Fact]
    public void The_list_rule_keeps_direct_growth_funds_five_years_old_lowest_yearly_cost_first_at_most_five()
    {
        var candidates = new[]
        {
            Fund(1, "Regular plan", 0.05, plan: "regular"),
            Fund(2, "IDCW option", 0.05, option: "idcw"),
            Fund(3, "Four years old", 0.05, ageYears: 4),
            Fund(4, "C fund", 0.30),
            Fund(5, "B fund", 0.20),
            Fund(6, "A fund", 0.20),
            Fund(7, "No cost known", null),
            Fund(8, "D fund", 0.40),
            Fund(9, "E fund", 0.50),
            Fund(10, "F fund", 0.60),
            Fund(11, "Exactly five years", 0.10, ageYears: 5),
        };

        var list = MutualFundTypesService.Apply(candidates, AsOf, take: 10);

        // At most five, whatever is asked; the lowest cost first, a tie by name; no regular, IDCW or younger fund.
        Assert.Equal(new[] { 11, 6, 5, 4, 8 }, list.Select(c => c.SchemeCode));
        Assert.Equal(new[] { 11, 6, 5 }, MutualFundTypesService.Apply(candidates, AsOf, take: 3).Select(c => c.SchemeCode));
    }

    [Fact]
    public void The_list_rule_leaves_out_a_fund_with_a_lock_in()
    {
        // 360 ONE ELSS Tax Saver Nifty 50 Index Fund (151165) is typed a Nifty 50 index fund but holds money for 3 years;
        // once 5 years old (Jan 2028) it would otherwise be the cheapest in Start here's Nifty 50 list.
        const string name = "360 ONE ELSS Tax Saver Nifty 50 Index Fund";
        const string index = "Open Ended Schemes(Other Scheme - Index Funds)";
        Assert.Equal(FundTypes.Nifty50Index, FundTypes.Of(index, name)?.Id);
        var elss = Fund(1, name, 0.05) with { LockInYears = FundTypes.LockInYears(index, name) };

        var list = MutualFundTypesService.Apply([elss, Fund(2, "UTI Nifty 50 Index Fund", 0.20)], AsOf, take: 5);

        Assert.Equal(new[] { 2 }, list.Select(c => c.SchemeCode));
        Assert.Contains("no lock-in", MutualFundTypesService.Rule, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "360 ONE ELSS Tax Saver Nifty 50 Index Fund", 3)]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "Navi ELSS Tax saver Nifty 50 Index Fund", 3)]
    [InlineData("Open Ended Schemes(Equity Scheme - ELSS)", "Axis Long Term Equity Fund", 3)]
    [InlineData("Open Ended Schemes(Equity Schemes - ELSS- Tax Saver Fund)", "Some Fund", 3)]
    [InlineData("Open Ended Schemes(Equity Scheme - Flexi Cap Fund)", "Some Tax Saving Fund", 3)]
    [InlineData("Open Ended Schemes(Other Scheme - Index Funds)", "UTI Nifty 50 Index Fund", null)]
    [InlineData("Open Ended Schemes(Equity Scheme - Large Cap Fund)", "Taxable Bluechip Fund", null)]
    public void An_elss_scheme_has_a_three_year_lock_in_by_its_category_or_its_name(string category, string name, int? years) =>
        Assert.Equal(years, FundTypes.LockInYears(category, name));

    [Fact]
    public void A_fund_without_a_known_cost_comes_after_every_fund_with_one()
    {
        var list = MutualFundTypesService.Apply([Fund(1, "A no cost", null), Fund(2, "Z costly", 2.0)], AsOf, take: 5);
        Assert.Equal(new[] { 2, 1 }, list.Select(c => c.SchemeCode));
    }

    [Theory]
    [InlineData("2013-01-02", 13)]
    [InlineData("2021-12-07", 5)]
    [InlineData("2021-12-08", 4)]
    public void Age_is_whole_years(string first, int years) =>
        Assert.Equal(years, MutualFundTypesService.AgeYears(DateOnly.Parse(first), AsOf));

    // ---------- the figures ----------

    [Fact]
    public void Median_and_quartiles_interpolate_between_the_nearest_values()
    {
        double[] values = [4, 1, 3, 2];
        Assert.Equal(2.5, FundTypeFigures.Median(values));
        Assert.Equal(1.75, FundTypeFigures.Percentile(values, 0.25));
        Assert.Equal(3.25, FundTypeFigures.Percentile(values, 0.75));
        Assert.Equal(3, FundTypeFigures.Median([1, 3, 5]));
        Assert.Equal(7, FundTypeFigures.Median([7]));
        Assert.Null(FundTypeFigures.Median([]));
    }

    [Fact]
    public void A_types_row_is_its_funds_medians_with_the_counts()
    {
        var funds = new[]
        {
            new FundTypeFigures.Fund(11, 0.07, 0.065, 0.06, 0.07, 0.01, Fall(-0.001, 10)),
            new FundTypeFigures.Fund(12, 0.08, 0.07, 0.065, 0.09, 0.02, Fall(-0.003, 20)),
            new FundTypeFigures.Fund(13, 0.09, null, 0.07, null, null, null),
        };

        var row = FundTypeFigures.Compute("liquid", funds, AsOf, DateTime.UtcNow);

        Assert.Equal((3, 0.08, 3), (row.Funds, row.Median1y!.Value, row.Funds1y));
        Assert.Equal(0.0675, row.Median3y!.Value, 10);
        Assert.Equal(0.065, row.Median5y!.Value, 10);
        Assert.Equal((0.08, 2), (row.Median10y!.Value, row.Funds10y));
        Assert.Equal(0.075, row.Quartile1_10y!.Value, 10);
        Assert.Equal(0.085, row.Quartile3_10y!.Value, 10);
        Assert.Equal(0.0625, row.Quartile1_5y!.Value, 10);
        Assert.Equal(0.0675, row.Quartile3_5y!.Value, 10);
        Assert.Equal(0.015, row.MedianVolatility!.Value, 10);
        Assert.Equal((-0.002, 2), (row.WorstFall!.Value, row.WorstFallFunds));
        // Both falls are 0.001 from the median: the lower scheme code is the typical fund.
        Assert.Equal((11, -0.001), (row.TypicalFallScheme, row.TypicalFall));
        Assert.Equal(new DateOnly(2020, 1, 10), row.TypicalFallPeak);
        Assert.Equal(new DateOnly(2020, 3, 10), row.TypicalFallTrough);
        Assert.Equal(new DateOnly(2020, 11, 10), row.TypicalFallRecovered);
    }

    /// <summary>A fall with its high in January 2020, the low in March and the recovery in November, on <paramref name="day"/>.</summary>
    private static DrawdownResult Fall(double fall, int day) =>
        new(null, new DateOnly(2016, 1, 1), AsOf, fall, new DateOnly(2020, 1, day), 100, new DateOnly(2020, 3, day), 100 * (1 + fall),
            new DateOnly(2020, 11, day));

    [Fact]
    public void The_typical_fund_is_the_one_whose_fall_is_nearest_the_median()
    {
        var funds = new[]
        {
            new FundTypeFigures.Fund(1, null, null, null, null, null, Fall(-0.45, 2)),
            new FundTypeFigures.Fund(2, null, null, null, null, null, Fall(-0.38, 3)),
            new FundTypeFigures.Fund(3, null, null, null, null, null, Fall(-0.30, 4)),
            new FundTypeFigures.Fund(4, null, null, null, null, null, null),
        };

        var row = FundTypeFigures.Compute("index-nifty-50", funds, AsOf, DateTime.UtcNow);

        Assert.Equal(-0.38, row.WorstFall!.Value, 10);
        Assert.Equal((2, -0.38), (row.TypicalFallScheme, row.TypicalFall));
        Assert.Equal(new DateOnly(2020, 3, 3), row.TypicalFallTrough);
    }

    [Fact]
    public void A_type_with_no_fall_has_no_typical_fund()
    {
        var row = FundTypeFigures.Compute("liquid", [new FundTypeFigures.Fund(1, 0.07, null, null, null, null, null)], AsOf, DateTime.UtcNow);

        Assert.Null(row.WorstFall);
        Assert.Null(row.TypicalFallScheme);
        Assert.Null(row.TypicalFallPeak);
    }

    private static NavSeries Line(DateOnly from, DateOnly to, Func<DateOnly, double> nav)
    {
        var points = new List<NavPoint>();
        for (var d = from; d <= to; d = d.AddDays(1)) points.Add(new NavPoint(d, nav(d)));
        return new NavSeries(points);
    }

    [Fact]
    public void The_worst_fall_counts_only_funds_that_lived_through_march_2020()
    {
        // 100, down to 62.1 in March 2020, back to 120.
        double Crash(DateOnly d) => d < new DateOnly(2020, 2, 1) ? 100 : d <= new DateOnly(2020, 3, 24) ? 100 - 37.9 * (d.DayNumber - new DateOnly(2020, 2, 1).DayNumber) / 52.0 : 120;
        var old = Line(new DateOnly(2016, 1, 1), AsOf, Crash);
        Assert.Equal(-0.379, FundTypeFigures.WorstFall(old)!.Value, 3);
        var fall = FundTypeFigures.WorstFallOf(old)!;
        Assert.Equal((new DateOnly(2016, 1, 1), new DateOnly(2020, 3, 24)), (fall.Peak, fall.Trough)); // the high is the first day at 100
        Assert.Equal(new DateOnly(2020, 3, 25), fall.Recovery);

        var young = Line(new DateOnly(2020, 6, 1), AsOf, _ => 120);
        Assert.Null(FundTypeFigures.WorstFall(young));
    }

    [Fact]
    public void The_worst_year_is_the_lowest_change_over_12_months_in_a_row()
    {
        // Flat at 100, 75 from 24 Mar 2020 to 23 Mar 2021, then 130: the worst 12 months end on the low and start a year
        // before it, at the old level: −25%.
        static double Nav(DateOnly d) => d < new DateOnly(2020, 3, 24) ? 100 : d < new DateOnly(2021, 3, 24) ? 75 : 130;
        var year = FundTypeFigures.WorstYearOf(Line(new DateOnly(2016, 1, 1), AsOf, Nav))!;
        Assert.Equal(-0.25, year.Return, 10);
        Assert.Equal((new DateOnly(2019, 3, 24), new DateOnly(2020, 3, 24)), (year.Start, year.End));

        // A steady rise has a worst year too: its smallest gain, the last year's (the same rupees on a bigger base).
        var from = new DateOnly(2016, 1, 1);
        var rising = FundTypeFigures.WorstYearOf(Line(from, AsOf, d => 100 + 0.01 * (d.DayNumber - from.DayNumber)))!;
        Assert.True(rising.Return > 0);
        Assert.Equal(AsOf, rising.End);

        // Like the worst fall, only funds that lived through March 2020; and less than a year of NAVs has none.
        Assert.Null(FundTypeFigures.WorstYearOf(Line(new DateOnly(2020, 6, 1), AsOf, _ => 100)));
        Assert.Null(FundTypeFigures.WorstYearOf(Line(new DateOnly(2019, 6, 1), new DateOnly(2020, 3, 1), _ => 100)));
    }

    [Fact]
    public void A_gap_longer_than_a_week_is_not_read_as_a_year()
    {
        // 100 to 30 Jun 2018, no NAVs for 18 months, then 80 from 1 Jan 2020: the 20% between lies across the gap, and
        // no NAV is within a week of a year before any day of 2020, so only the flat years either side count.
        var points = new List<NavPoint>();
        for (var d = new DateOnly(2016, 1, 1); d <= new DateOnly(2022, 12, 31); d = d.AddDays(1))
        {
            if (d > new DateOnly(2018, 6, 30) && d < new DateOnly(2020, 1, 1)) continue;
            points.Add(new NavPoint(d, d < new DateOnly(2020, 1, 1) ? 100 : 80));
        }

        Assert.Equal(0, FundTypeFigures.WorstYearOf(new NavSeries(points))!.Return, 10);
    }

    [Fact]
    public void A_types_worst_year_is_the_median_with_the_dates_of_the_fund_nearest_it()
    {
        var y = (double r, int day) => new FundTypeFigures.WorstYear(r, new DateOnly(2019, 3, day), new DateOnly(2020, 3, day));
        var funds = new[]
        {
            new FundTypeFigures.Fund(1, null, null, null, null, null, null, y(-0.30, 20)),
            new FundTypeFigures.Fund(2, null, null, null, null, null, null, y(-0.26, 23)),
            new FundTypeFigures.Fund(3, null, null, null, null, null, null, y(-0.20, 24)),
            new FundTypeFigures.Fund(4, null, null, null, null, null, null),
        };

        var row = FundTypeFigures.Compute("index-nifty-50", funds, AsOf, DateTime.UtcNow);

        Assert.Equal(-0.26, row.WorstYear!.Value, 10);
        Assert.Equal(3, row.WorstYearFunds);
        Assert.Equal((new DateOnly(2019, 3, 23), new DateOnly(2020, 3, 23)), (row.WorstYearStart, row.WorstYearEnd));
        Assert.Equal((new DateOnly(2020, 3, 1), 3), (row.WorstYearCommonMonth, row.WorstYearCommonFunds));
        Assert.Null(FundTypeFigures.Compute("liquid", [funds[3]], AsOf, DateTime.UtcNow).WorstYear);
    }

    [Fact]
    public void A_types_worst_year_also_names_the_month_most_of_its_funds_worst_ended_in()
    {
        // Balanced advantage on 8 Dec 2026: the middle fund's worst 12 months ended in September 2025, most funds' in March 2020.
        var march = (double r) => new FundTypeFigures.WorstYear(r, new DateOnly(2019, 3, 23), new DateOnly(2020, 3, 23));
        var funds = new[]
        {
            new FundTypeFigures.Fund(1, null, null, null, null, null, null, march(-0.30)),
            new FundTypeFigures.Fund(2, null, null, null, null, null, null, march(-0.25)),
            new FundTypeFigures.Fund(3, null, null, null, null, null, null, new FundTypeFigures.WorstYear(-0.16, new DateOnly(2024, 9, 26), new DateOnly(2025, 9, 26))),
            new FundTypeFigures.Fund(4, null, null, null, null, null, null, new FundTypeFigures.WorstYear(-0.05, new DateOnly(2024, 1, 3), new DateOnly(2025, 1, 3))),
            new FundTypeFigures.Fund(5, null, null, null, null, null, null, new FundTypeFigures.WorstYear(-0.02, new DateOnly(2022, 6, 1), new DateOnly(2023, 6, 1))),
        };

        var row = FundTypeFigures.Compute("balanced-advantage", funds, AsOf, DateTime.UtcNow);

        Assert.Equal(-0.16, row.WorstYear!.Value, 10);
        Assert.Equal(new DateOnly(2025, 9, 26), row.WorstYearEnd);
        Assert.Equal((new DateOnly(2020, 3, 1), 2), (row.WorstYearCommonMonth, row.WorstYearCommonFunds));

        // On a tie the middle fund's own month is named, so nothing is added beside its dates.
        var tie = FundTypeFigures.Compute("balanced-advantage", funds[1..4], AsOf, DateTime.UtcNow);
        Assert.Equal(new DateOnly(2025, 9, 26), tie.WorstYearEnd);
        Assert.Equal((new DateOnly(2025, 9, 1), 1), (tie.WorstYearCommonMonth, tie.WorstYearCommonFunds));
    }

    [Fact]
    public async Task The_ranking_writes_each_types_figures_from_its_direct_plans_across_both_amfi_spellings()
    {
        await using var db = MutualFundReportJobsTests.Db();
        var start = new DateOnly(2015, 1, 1);
        Seed(db, 1, "Open Ended Schemes(Debt Scheme - Liquid Fund)", "Old Liquid Fund", "direct", start, 0.06);
        Seed(db, 2, "Open Ended Schemes(Income/Debt Oriented Schemes - Liquid Fund)", "New Liquid Fund", "direct", start, 0.07);
        Seed(db, 3, "Open Ended Schemes(Debt Scheme - Liquid Fund)", "Old Liquid Fund", "regular", start, 0.05);
        Seed(db, 4, "Open Ended Schemes(Other Scheme - Index Funds)", "UTI Nifty 50 Index Fund", "direct", start, 0.12);
        Seed(db, 5, "Open Ended Schemes(Other Scheme - Index Funds)", "UTI Nifty Next 50 Index Fund", "direct", start, 0.14);
        await db.SaveChangesAsync();

        var (schemes, types) = await new MutualFundStatsJob(db, NullLogger<MutualFundStatsJob>.Instance).ComputeAllAsync(AsOf, DateTime.UtcNow, default);

        Assert.Equal(5, schemes.Count);
        var liquid = types.Single(t => t.TypeId == "liquid");
        Assert.Equal(2, liquid.Funds);      // the direct plans of both spellings; the regular plan is not a direct fund
        Assert.Equal(0.065, liquid.Median5y!.Value, 4);
        Assert.Equal(0.065, liquid.Median10y!.Value, 4);
        Assert.Equal(2, liquid.WorstFallFunds);
        Assert.Equal(0, liquid.WorstFall!.Value, 6);
        Assert.Equal(0.12, types.Single(t => t.TypeId == FundTypes.Nifty50Index).Median5y!.Value, 4);
        Assert.Equal(0.14, types.Single(t => t.TypeId == "index-equity").Median5y!.Value, 4);
    }

    [Fact]
    public async Task A_types_funds_follow_the_rule_with_the_ranking_figures()
    {
        await using var db = MutualFundReportJobsTests.Db();
        var old = new DateOnly(2015, 1, 1);
        Seed(db, 1, "Open Ended Schemes(Debt Scheme - Liquid Fund)", "Old Liquid Fund", "direct", old, 0.06);
        Seed(db, 2, "Open Ended Schemes(Income/Debt Oriented Schemes - Liquid Fund)", "New Liquid Fund", "direct", old, 0.07);
        Seed(db, 3, "Open Ended Schemes(Debt Scheme - Liquid Fund)", "Young Liquid Fund", "direct", new DateOnly(2023, 1, 2), 0.07);
        await db.SaveChangesAsync();
        var schemes = await new MutualFundStatsJob(db, NullLogger<MutualFundStatsJob>.Instance).ComputeAsync(AsOf, DateTime.UtcNow, default);
        schemes.Single(s => s.SchemeCode == 1).TerPct = 0.20;
        schemes.Single(s => s.SchemeCode == 2).TerPct = 0.10;
        db.MutualFundSchemeStats.AddRange(schemes);
        await db.SaveChangesAsync();

        var result = await new MutualFundTypesService(db).FundsAsync("liquid", 3, default);

        Assert.NotNull(result);
        Assert.Equal((3, 2), (result!.Funds, result.Matching));
        Assert.Equal(new[] { 2, 1 }, result.Rows.Select(r => r.SchemeCode));
        Assert.Equal(0.10, result.Rows[0].TerPct);
        Assert.Equal(7.0, result.Rows[0].Return5yPct!.Value, 4);
        Assert.Equal(11, result.Rows[0].AgeYears);
        Assert.Equal(MutualFundTypesService.Rule, result.Rule);
        Assert.Null(await new MutualFundTypesService(db).FundsAsync("no-such-type", 3, default));
    }

    private static void Seed(AlgoTrading.Infrastructure.Persistence.TradingDbContext db, int code, string category, string name, string plan,
        DateOnly start, double yearly)
    {
        db.MutualFundSchemes.Add(new MutualFundScheme
        {
            SchemeCode = code, SchemeName = name, Amc = "AMC", Plan = plan, Option = "growth", Category = category,
            FirstNavDate = start, LastNavDate = AsOf, IsActive = true,
        });
        for (var d = start; d <= AsOf; d = d.AddDays(1))
        {
            double nav = 10 * Math.Pow(1 + yearly, (d.DayNumber - start.DayNumber) / 365.0);
            db.MutualFundNavs.Add(new MutualFundNav { SchemeCode = code, Date = d, Nav = (decimal)nav });
        }
    }
}
