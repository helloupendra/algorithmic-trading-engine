using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services.MutualFunds;
using AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlgoTrading.UnitTests;

/// <summary>
/// NAV jumps that are not market moves (8 Dec 2026): a unit's face-value change read as a return gave Edelweiss
/// Liquid Fund a 10-year return of 68% a year. One rule (<see cref="NavJumps"/>) for the ranking, the report, the
/// comparison and the NAV endpoint the calculators use.
/// </summary>
public sealed class MutualFundNavJumpTests
{
    private const string Liquid = "Open Ended Schemes(Debt Scheme - Liquid Fund)";
    private const string LargeCap = "Open Ended Schemes(Equity Scheme - Large Cap Fund)";
    private static readonly DateOnly AsOf = new(2026, 12, 4);
    private static readonly DateOnly FaceValueDay = new(2017, 7, 2);
    private static readonly DateOnly OddJumpDay = new(2022, 3, 31);

    /// <summary>
    /// A NAV every calendar day from 2015 to <see cref="AsOf"/>, growing <paramref name="yearly"/> a year from ₹20,
    /// multiplied by <paramref name="jump"/> from <paramref name="jumpDay"/> on.
    /// </summary>
    private static List<NavPoint> Navs(double yearly, DateOnly jumpDay, double jump)
    {
        var start = new DateOnly(2015, 1, 1);
        var points = new List<NavPoint>();
        for (var d = start; d <= AsOf; d = d.AddDays(1))
        {
            double nav = 20 * Math.Pow(1 + yearly, (d.DayNumber - start.DayNumber) / 365.0);
            points.Add(new NavPoint(d, d >= jumpDay ? nav * jump : nav));
        }

        return points;
    }

    [Theory]
    [InlineData(100.0359, false, NavJumpKind.UnitChange, 100)]     // Edelweiss Liquid, 2 Jul 2017
    [InlineData(10.0014, true, NavJumpKind.UnitChange, 10)]        // ICICI Prudential Overnight, 17 Aug 2022
    [InlineData(0.0101, false, NavJumpKind.UnitChange, 0.01)]      // a ₹1,000 unit back to ₹10
    [InlineData(2.2184, true, NavJumpKind.Unexplained, 1)]         // a debt fund's NAV more than doubling in a day
    [InlineData(1.6, false, NavJumpKind.Unexplained, 1)]
    [InlineData(0.4978, true, NavJumpKind.Unexplained, 1)]
    [InlineData(1.12, true, NavJumpKind.Unexplained, 1)]           // a debt fund up 12% in a day
    public void A_ratio_no_market_gives_is_a_unit_change_or_unexplained(double ratio, bool debt, NavJumpKind kind, double factor)
    {
        Assert.Equal((kind, factor), NavJumps.Classify(ratio, debt));
    }

    [Theory]
    [InlineData(1.12, false)]   // an equity fund's very good day
    [InlineData(0.87, false)]   // its worst (23 Mar 2020)
    [InlineData(0.70, true)]    // a debt fund's credit write-down: a real loss, and it must show
    [InlineData(1.0003, true)]
    public void A_market_move_is_left_alone(double ratio, bool debt)
    {
        Assert.Null(NavJumps.Classify(ratio, debt));
    }

    [Fact]
    public void A_face_value_change_is_scaled_out_so_the_return_is_the_fund_s()
    {
        var raw = new NavSeries(Navs(0.06, FaceValueDay, 100));

        // Read as it is stored, the ₹10-to-₹1,000 change is a return of about 60% a year over ten years.
        Assert.True(FundAnalytics.Trailing(raw, 10).Cagr > 0.5);

        var check = NavJumps.Check(raw, debt: true);

        var jump = Assert.Single(check.Jumps);
        Assert.Equal((NavJumpKind.UnitChange, 100.0, FaceValueDay), (jump.Kind, jump.Factor, jump.Date));
        Assert.Null(check.Cut);
        Assert.Null(check.Series.CutNote);
        Assert.Equal(raw.Count, check.Series.Count);
        Assert.Equal(raw[raw.Count - 1].Value, check.Series[check.Series.Count - 1].Value);   // today's NAV as AMFI publishes it
        Assert.Equal(0.06, FundAnalytics.Trailing(check.Series, 10).Cagr!.Value, 6);
        Assert.Equal(0.06, FundAnalytics.Trailing(check.Series, 1).Cagr!.Value, 6);
        Assert.Contains("the unit's face value changed", check.Headline, StringComparison.Ordinal);
        Assert.Contains("multiplied by 100", check.Headline, StringComparison.Ordinal);
        // A day's swing stays a day's swing.
        Assert.True(FundAnalytics.Volatility(check.Series, null)!.Annualised < 0.001);
    }

    [Fact]
    public void A_one_day_typo_by_a_power_of_ten_undoes_itself()
    {
        var points = Navs(0.06, AsOf.AddDays(1), 1);
        int i = points.FindIndex(p => p.Date == new DateOnly(2020, 5, 5));
        points[i] = points[i] with { Value = points[i].Value * 100 };

        var check = NavJumps.Check(new NavSeries(points), debt: true);

        Assert.Equal(2, check.Jumps.Count);
        Assert.All(check.Jumps, j => Assert.Equal(NavJumpKind.UnitChange, j.Kind));
        Assert.Equal(0.06, FundAnalytics.Trailing(check.Series, 10).Cagr!.Value, 6);
        Assert.Equal(points[i - 1].Value * Math.Pow(1.06, 1 / 365.0), check.Series[i].Value, 6);
    }

    [Fact]
    public void No_return_is_computed_across_an_unexplained_jump_and_the_reason_is_said()
    {
        var raw = new NavSeries(Navs(0.12, OddJumpDay, 2));

        var check = NavJumps.Check(raw, debt: false);

        Assert.Equal(NavJumpKind.Unexplained, check.Cut!.Kind);
        Assert.Equal(OddJumpDay, check.Series.First);
        Assert.Equal(new DateOnly(2015, 1, 1), check.RawFirst);
        var fiveYears = FundAnalytics.Trailing(check.Series, 5);
        Assert.Null(fiveYears.Cagr);
        Assert.Contains("the NAVs used start on 31 Mar 2022", fiveYears.Missing, StringComparison.Ordinal);
        Assert.Contains("(×2)", fiveYears.Missing, StringComparison.Ordinal);
        Assert.Contains("no return is computed across it", fiveYears.Missing, StringComparison.Ordinal);
        Assert.Equal(0.12, FundAnalytics.Trailing(check.Series, 1).Cagr!.Value, 6);
        var example = FundAnalytics.Example(check.Series, 5);
        Assert.Null(example.Sip);
        Assert.Contains("the NAVs used start on 31 Mar 2022", example.Missing, StringComparison.Ordinal);
        // The series as it stood on a day keeps its reason.
        Assert.Equal(check.Series.CutNote, check.Series.Until(new DateOnly(2025, 1, 1)).CutNote);
    }

    [Fact]
    public void Two_navs_more_than_a_month_apart_are_not_read_as_one_move()
    {
        var points = new[]
        {
            new NavPoint(new DateOnly(2018, 1, 1), 10),
            new NavPoint(new DateOnly(2018, 3, 1), 100),
            new NavPoint(new DateOnly(2018, 3, 2), 100.1),
        };

        Assert.Empty(NavJumps.Check(new NavSeries(points), debt: false).Jumps);
    }

    [Fact]
    public async Task The_ranking_scales_a_face_value_change_and_leaves_a_period_across_an_unexplained_jump_blank()
    {
        await using var db = MutualFundReportJobsTests.Db();
        Seed(db, 1, Liquid, Navs(0.06, FaceValueDay, 100));
        Seed(db, 2, LargeCap, Navs(0.12, OddJumpDay, 2));
        Seed(db, 3, LargeCap, Navs(0.10, AsOf.AddDays(1), 1));
        await db.SaveChangesAsync();

        var rows = await new MutualFundStatsJob(db, NullLogger<MutualFundStatsJob>.Instance).ComputeAsync(AsOf, DateTime.UtcNow, default);

        var liquid = rows.Single(r => r.SchemeCode == 1);
        Assert.Equal(0.06, liquid.Return10y!.Value, 6);
        Assert.Equal(0.06, liquid.Return5y!.Value, 6);
        Assert.Contains("face value changed", liquid.NavNote, StringComparison.Ordinal);

        var odd = rows.Single(r => r.SchemeCode == 2);
        Assert.Equal(0.12, odd.Return1y!.Value, 6);
        Assert.Equal(0.12, odd.Return3y!.Value, 6);
        Assert.Null(odd.Return5y);
        Assert.Null(odd.Return10y);
        Assert.Contains("no return is computed across it", odd.NavNote, StringComparison.Ordinal);
        Assert.Equal(3, odd.VolatilityYears);   // three years back is after the jump

        var plain = rows.Single(r => r.SchemeCode == 3);
        Assert.Null(plain.NavNote);
        Assert.Equal(0.10, plain.Return10y!.Value, 6);
        // The two equity funds rank by 1 year; only the plain one has 5 years.
        Assert.Equal((1, 1), (plain.Rank5y, plain.Peers5y));
    }

    [Fact]
    public async Task The_report_the_comparison_and_the_nav_endpoint_use_the_same_rule()
    {
        await using var db = MutualFundReportJobsTests.Db();
        Seed(db, 1, Liquid, Navs(0.06, FaceValueDay, 100));
        Seed(db, 2, LargeCap, Navs(0.12, OddJumpDay, 2));
        await db.SaveChangesAsync();
        var reports = new MutualFundReports(db, new MutualFundReportJobsTests.CountingSettings(), Options.Create(new MutualFundsOptions()));

        var (liquid, _) = await reports.ReportAsync(1, null, default);
        Assert.Equal(6.0, liquid!.Returns.Single(p => p.Years == 10).CagrPct!.Value, 4);
        Assert.Contains(liquid.Notes, n => n.Contains("face value changed", StringComparison.Ordinal));

        var (odd, _) = await reports.ReportAsync(2, null, default);
        Assert.Equal(OddJumpDay, odd!.History.FirstDate);
        Assert.StartsWith("NAVs used from 31 Mar 2022", odd.History.Note, StringComparison.Ordinal);
        Assert.Contains("no return is computed across it", odd.History.Note, StringComparison.Ordinal);
        Assert.Null(odd.Returns.Single(p => p.Years == 5).CagrPct);
        Assert.Contains("the NAVs used start on 31 Mar 2022", odd.Returns.Single(p => p.Years == 5).Missing, StringComparison.Ordinal);
        Assert.Equal(12.0, odd.Returns.Single(p => p.Years == 1).CagrPct!.Value, 4);

        var (compare, _) = await reports.CompareAsync([1, 2], default);
        Assert.Equal(6.0, compare!.Funds[0].Returns.Single(p => p.Years == 10).CagrPct!.Value, 4);
        Assert.Null(compare.Funds[1].Returns.Single(p => p.Years == 10).CagrPct);

        var queries = new MutualFundQueries(db, new MarketReplayTests.TestCalendar(), new MutualFundReportJobsTests.CountingSettings(),
            new MutualFundStatus(), Options.Create(new MutualFundsOptions()), new NoHttpFactory());
        var nav = await queries.NavAsync(1, null, null, default);
        var jump = Assert.Single(nav!.Jumps);
        Assert.Equal(("unit-change", 100.0, FaceValueDay), (jump.Kind, jump.Factor, jump.Date));
        Assert.Equal("unexplained", Assert.Single((await queries.NavAsync(2, null, null, default))!.Jumps).Kind);
    }

    private static void Seed(AlgoTrading.Infrastructure.Persistence.TradingDbContext db, int code, string category, List<NavPoint> navs)
    {
        db.MutualFundSchemes.Add(new MutualFundScheme
        {
            SchemeCode = code, SchemeName = $"Fund {code}", Amc = "AMC", Plan = "direct", Option = "growth", Category = category,
            FirstNavDate = navs[0].Date, LastNavDate = navs[^1].Date, IsActive = true,
        });
        db.MutualFundNavs.AddRange(navs.Select(p => new MutualFundNav { SchemeCode = code, Date = p.Date, Nav = (decimal)p.Value }));
    }

    private sealed class NoHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No HTTP in this test.");
    }
}
