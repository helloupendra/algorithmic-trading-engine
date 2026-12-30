using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Services.ChainMetrics;
using static AlgoTrading.Infrastructure.Services.ChainMetrics.VolumeProfileMath;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The volume zones by hand: a window from 0 to 110 in rows of one point, so a
/// minute that traded inside one point puts its volume in one row.
/// </summary>
public class VolumeZonesTests
{
    private static readonly DateOnly Mon = new(2026, 12, 28), Tue = new(2026, 12, 29);

    private static DateTime At(DateOnly day, int minute) => IstTime.FromIst(day.ToDateTime(new TimeOnly(9, 15))).AddMinutes(minute);

    private static FutureRow Bar(DateOnly day, int minute, decimal low, decimal high, long volume, decimal? close = null) =>
        new("F", At(day, minute), low, high, low, close ?? high, volume);

    /// <summary>Volume in single rows, over a window held open from 0 to 110 by a minute that spread 110 units over it.</summary>
    private static List<FutureRow> Rows(params (int Row, long Volume)[] at)
    {
        var bars = new List<FutureRow> { Bar(Mon, 0, 0m, 110m, 110) };
        bars.AddRange(at.Select((x, i) => Bar(Mon, i + 1, x.Row + 0.2m, x.Row + 0.8m, x.Volume)));
        return bars;
    }

    [Fact]
    public void Zones_are_the_busy_rows_numbered_outward_from_the_price()
    {
        var found = VolumeZones.Build(Rows((20, 799), (45, 999), (70, 599), (90, 499)), 60m)!;

        Assert.Equal(["R2", "R1", "S1", "S2"], found.Zones.Select(z => z.Label));
        Assert.Equal([90.5, 70.5, 45.5, 20.5], found.Zones.Select(z => Math.Round(z.Peak, 6)));
        Assert.Equal([0.5, 0.6, 1.0, 0.8], found.Zones.Select(z => Math.Round(z.Strength, 6)));
        Assert.Equal(45.5, found.Poc, 6);
        // To the nearer edge: R1 is 70 to 71, S1 is 45 to 46.
        Assert.Equal([30, 10, 14, 39], found.Zones.Select(z => (int)Math.Round(z.Distance)));
    }

    [Fact]
    public void A_row_under_45_percent_of_the_POC_is_no_zone()
    {
        var found = VolumeZones.Build(Rows((20, 999), (50, 449), (80, 448)), 10m)!;
        Assert.Equal([50.5, 20.5], found.Zones.Select(z => Math.Round(z.Peak, 6))); // 450 of 1000 stays, 449 does not
    }

    [Fact]
    public void Each_side_keeps_its_five_fullest()
    {
        var up = Enumerable.Range(0, 7).Select(i => (Row: 40 + i * 10, Volume: 999L - i * 50)).ToArray();
        var found = VolumeZones.Build(Rows(up), 30m)!;
        Assert.Equal(["R5", "R4", "R3", "R2", "R1"], found.Zones.Select(z => z.Label));
        Assert.Equal(80.5, found.Zones[0].Peak, 6);
    }

    [Fact]
    public void Of_two_too_close_the_fuller_stays_and_a_slope_is_no_zone_of_its_own()
    {
        var close = VolumeZones.Build(Rows((40, 999), (49, 800)), 10m)!;
        Assert.Equal(40.5, Assert.Single(close.Zones).Peak, 6);
        Assert.Equal(2, VolumeZones.Build(Rows((40, 999), (50, 800)), 10m)!.Zones.Count);
    }

    [Fact]
    public void A_zone_is_as_thick_as_the_rows_that_hold_three_quarters_of_it_up_to_seven()
    {
        var some = Assert.Single(VolumeZones.Build(Rows((49, 700), (50, 999), (51, 800), (52, 760)), 10m)!.Zones);
        Assert.Equal((50, 53), ((int)Math.Round(some.Low), (int)Math.Round(some.High)));

        var plateau = Enumerable.Range(43, 15).Select(r => (r, r == 50 ? 999L : 990L)).ToArray();
        var wide = Assert.Single(VolumeZones.Build(Rows(plateau), 10m)!.Zones);
        Assert.Equal((47, 54), ((int)Math.Round(wide.Low), (int)Math.Round(wide.High)));
    }

    [Fact]
    public void With_the_price_inside_a_zone_its_distance_is_nothing()
    {
        var zone = Assert.Single(VolumeZones.Build(Rows((50, 999)), 50.4m)!.Zones);
        Assert.Equal(("R1", 0.0), (zone.Label, zone.Distance));
    }

    [Fact]
    public void Gaps_are_runs_of_thin_rows_nearest_the_price()
    {
        var full = Enumerable.Range(0, 110).Where(r => r is not (30 or 31 or 32 or 60 or 80 or 81)).Select(r => (r, 999L)).ToArray();
        var found = VolumeZones.Build(Rows(full), 40m)!;
        // Row 60 alone is one row, not a gap.
        Assert.Equal([(80, 82, 40), (30, 33, 7)], found.Gaps.Select(g => ((int)Math.Round(g.Low), (int)Math.Round(g.High), (int)Math.Round(g.Distance))));
    }

    [Fact]
    public void Nothing_traded_or_all_at_one_price_is_no_profile()
    {
        Assert.Null(VolumeZones.Build([], 10m));
        Assert.Null(VolumeZones.Build([Bar(Mon, 0, 5m, 9m, 0)], 10m));
        Assert.Null(VolumeZones.Build([Bar(Mon, 0, 5m, 5m, 10)], 10m));
    }

    [Fact]
    public void Fixed_counts_candles_over_days_and_session_reads_the_day_alone()
    {
        var bars = Enumerable.Range(0, 375).Select(m => Bar(Mon, m, 1m, 2m, 1)).Concat(Enumerable.Range(0, 12).Select(m => Bar(Tue, m, 1m, 2m, 1))).ToList();

        var (fix, candles) = VolumeZones.Window(bars, VolumeZones.Fixed, Tue, 5, 30, _ => 375, At(Tue, 12));
        // Tuesday's 09:15, 09:20 and the 09:25 still filling, and Monday's last 27.
        Assert.Equal((30, 12 + 27 * 5), (candles, fix.Count));

        var (day, own) = VolumeZones.Window(bars, VolumeZones.Session, Tue, 5, 30, _ => 375, At(Tue, 12));
        Assert.Equal((3, 12), (own, day.Count));
        Assert.Empty(VolumeZones.Window(bars, VolumeZones.Session, Tue, 5, 30, _ => 375, At(Tue, 0)).Minutes);
    }

    /// <summary>What a backtest needs: the zones for a moment do not change when what came after it is known.</summary>
    [Theory]
    [InlineData(VolumeZones.Fixed)]
    [InlineData(VolumeZones.Session)]
    public void Nothing_after_the_moment_is_read(string mode)
    {
        var random = new Random(7);
        decimal price = 25000m;
        var bars = new List<FutureRow>();
        foreach (var day in new[] { Mon, Tue })
            for (int m = 0; m < 375; m++)
            {
                price += random.Next(-12, 13);
                bars.Add(Bar(day, m, price - 5, price + 5, random.Next(100, 5000), price));
            }

        for (int minute = 1; minute < 375; minute += 37)
        {
            var moment = At(Tue, minute).AddSeconds(30); // the minute under way is not closed, so it is not read
            var then = VolumeZones.Window(bars.Where(b => b.BarStartUtc < At(Tue, minute)), mode, Tue, 5, 60, _ => 375, moment);
            var later = VolumeZones.Window(bars, mode, Tue, 5, 60, _ => 375, moment);
            Assert.Equal(then.Minutes, later.Minutes);
            var (a, b) = (VolumeZones.Build(then.Minutes, then.Minutes[^1].Close)!, VolumeZones.Build(later.Minutes, later.Minutes[^1].Close)!);
            Assert.Equal(a.Zones, b.Zones);
            Assert.Equal(a.Gaps, b.Gaps);
        }
    }
}
