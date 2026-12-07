using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services.ChainMetrics;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The option-chain alert rules: an ATM IV jump against the reading the set
/// minutes before, an OI surge against both its own OI and its side's, the
/// once-a-day keys, and the settings as the page stores them.
/// </summary>
public class ChainAlertRulesTests
{
    private static readonly DateTime T0 = new(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc); // 11:30 IST

    private static List<ChainAlertRules.IvPoint> Series(params double[] ivs) =>
        ivs.Select((v, i) => new ChainAlertRules.IvPoint(T0.AddMinutes(i), v)).ToList();

    // ------------------------------------------------------------- ATM IV

    [Fact]
    public void An_IV_rise_of_the_threshold_within_the_window_is_a_jump()
    {
        // 16.8 at 11:30, 18.1 at 11:35: NIFTY's move on 7 Dec at 12:20, in shape.
        var jump = ChainAlertRules.IvJump(Series(16.8, 16.9, 17.0, 17.4, 17.8, 18.1), minutes: 5, points: 1.0);

        Assert.NotNull(jump);
        Assert.True(jump!.Up);
        Assert.Equal(T0, jump.FromUtc);
        Assert.Equal(T0.AddMinutes(5), jump.ToUtc);
        Assert.Equal(1.3, jump.Change, 6);
    }

    [Fact]
    public void A_fall_is_a_jump_down()
    {
        var jump = ChainAlertRules.IvJump(Series(20.9, 20.5, 20.1, 19.9, 19.8, 19.7), minutes: 5, points: 1.0);

        Assert.NotNull(jump);
        Assert.False(jump!.Up);
    }

    [Fact]
    public void A_move_under_the_threshold_is_not_a_jump()
    {
        Assert.Null(ChainAlertRules.IvJump(Series(16.8, 16.9, 17.0, 17.2, 17.4, 17.7), minutes: 5, points: 1.0));
    }

    [Fact]
    public void A_reading_across_a_recording_gap_is_not_compared()
    {
        // The minute five back is missing and the nearest earlier is 20 minutes
        // old: a jump across a gap would be the gap, not the market.
        var points = new List<ChainAlertRules.IvPoint>
        {
            new(T0, 15.0),
            new(T0.AddMinutes(20), 17.5),
        };

        Assert.Null(ChainAlertRules.IvJump(points, minutes: 5, points: 1.0));
    }

    [Fact]
    public void Too_few_minutes_is_not_a_jump()
    {
        Assert.Null(ChainAlertRules.IvJump(Series(15.0, 18.0), minutes: 5, points: 1.0));
    }

    // ------------------------------------------------------------- OI surges

    private static OptionChainMinute Row(DateTime minute, decimal spot, double[] strikes, long?[] calls, long?[] puts) => new()
    {
        Underlying = "NIFTY",
        ExpiryDate = new DateOnly(2026, 12, 8),
        MinuteUtc = minute,
        CapturedUtc = minute,
        SpotPrice = spot,
        Forward = spot,
        Strikes = strikes,
        CallOi = calls,
        PutOi = puts,
    };

    private static double[] Strikes(double from, double step, int count) =>
        Enumerable.Range(0, count).Select(i => from + i * step).ToArray();

    [Fact]
    public void A_strike_that_builds_fast_and_large_is_a_surge()
    {
        // 21 strikes, 25,300 to 26,300; the index at 25,800. Every call 1,000,000
        // except the 26,000, which builds from 1,000,000 to 2,000,000: +100% of
        // itself and 1,000,000 of the calls' 22,000,000 (4.5%).
        var strikes = Strikes(25_300, 50, 21);
        var before = Enumerable.Repeat<long?>(1_000_000, 21).ToArray();
        var now = before.ToArray();
        int at = Array.IndexOf(strikes, 26_000.0);
        now[at] = 2_000_000;
        var puts = Enumerable.Repeat<long?>(1_000_000, 21).ToArray();

        var found = ChainAlertRules.OiSurges(
            Row(T0, 25_800m, strikes, before, puts),
            Row(T0.AddMinutes(15), 25_800m, strikes, now, puts),
            strikes: 10, percent: 25, sidePercent: 4);

        var surge = Assert.Single(found);
        Assert.Equal(26_000.0, surge.Strike);
        Assert.True(surge.IsCall);
        Assert.True(surge.Build);
        Assert.Equal(100.0, surge.Percent, 6);
        Assert.Equal(22_000_000, surge.SideTotal);
        Assert.Equal("oi:26000CE:build", ChainAlertRules.OiEvent(surge));
    }

    [Fact]
    public void A_thin_strike_doubling_is_not_a_surge()
    {
        // The 26,250 put goes 10,000 to 20,000: +100% of itself but a sliver of
        // the side, which is what the side threshold is for.
        var strikes = Strikes(25_300, 50, 21);
        var calls = Enumerable.Repeat<long?>(1_000_000, 21).ToArray();
        var before = Enumerable.Repeat<long?>(1_000_000, 21).ToArray();
        int at = Array.IndexOf(strikes, 26_250.0);
        before[at] = 10_000;
        var now = before.ToArray();
        now[at] = 20_000;

        Assert.Empty(ChainAlertRules.OiSurges(
            Row(T0, 25_800m, strikes, calls, before),
            Row(T0.AddMinutes(15), 25_800m, strikes, calls, now),
            strikes: 10, percent: 25, sidePercent: 4));
    }

    [Fact]
    public void An_unwind_is_a_surge_down_and_far_strikes_are_not_watched()
    {
        // Strikes 25,000 to 26,600; the index at 25,800, so ±10 strikes is
        // 25,300 to 26,300. The 25,500 put unwinds by half: watched. The 25,000
        // put unwinds by half too: 16 strikes away, not watched.
        var strikes = Strikes(25_000, 50, 33);
        var calls = Enumerable.Repeat<long?>(1_000_000, 33).ToArray();
        var before = Enumerable.Repeat<long?>(1_000_000, 33).ToArray();
        var now = before.ToArray();
        now[Array.IndexOf(strikes, 25_500.0)] = 500_000;
        now[Array.IndexOf(strikes, 25_000.0)] = 500_000;

        var found = ChainAlertRules.OiSurges(
            Row(T0, 25_800m, strikes, calls, before),
            Row(T0.AddMinutes(15), 25_800m, strikes, calls, now),
            strikes: 10, percent: 25, sidePercent: 2);

        var surge = Assert.Single(found);
        Assert.Equal(25_500.0, surge.Strike);
        Assert.False(surge.IsCall);
        Assert.False(surge.Build);
        Assert.Equal(-50.0, surge.Percent, 6);
        Assert.Equal("oi:25500PE:unwind", ChainAlertRules.OiEvent(surge));
    }

    [Fact]
    public void A_strike_with_no_OI_before_is_not_a_surge()
    {
        var strikes = Strikes(25_300, 50, 21);
        var calls = Enumerable.Repeat<long?>(1_000_000, 21).ToArray();
        var before = Enumerable.Repeat<long?>(1_000_000, 21).ToArray();
        before[0] = null;
        var now = Enumerable.Repeat<long?>(1_000_000, 21).ToArray();
        now[0] = 5_000_000;

        Assert.Empty(ChainAlertRules.OiSurges(
            Row(T0, 25_800m, strikes, calls, before),
            Row(T0.AddMinutes(15), 25_800m, strikes, calls, now),
            strikes: 10, percent: 25, sidePercent: 4));
    }

    // ------------------------------------------------------------- keys and settings

    [Fact]
    public void An_event_has_one_key_a_day()
    {
        Assert.Equal("chain:NIFTY:2026-12-07:band-up", ChainAlertRules.DedupeKey("NIFTY", new DateOnly(2026, 12, 7), "band-up"));
    }

    [Fact]
    public void No_stored_settings_are_the_defaults()
    {
        var settings = ChainAlertSettings.Parse(null, out var problem);

        Assert.Null(problem);
        Assert.True(settings.BandBreak && settings.IvJump && settings.OiSurge && settings.RecorderStall && settings.Telegram);
        Assert.Equal(new[] { "NIFTY", "BANKNIFTY", "SENSEX" }, settings.Underlyings);
        Assert.Equal(1.0, settings.IvJumpPoints);
        Assert.Equal(25, settings.OiSurgePercent);
        Assert.Equal(4, settings.OiSurgeSidePercent);
    }

    [Fact]
    public void Stored_settings_round_trip_and_a_missing_field_takes_its_default()
    {
        var stored = (ChainAlertSettings.Default with { IvJump = false, IvJumpPoints = 2, Underlyings = ["nifty", " sensex", "NIFTY"] }).Normalised();
        var back = ChainAlertSettings.Parse(stored.ToJson(), out var problem);

        Assert.Null(problem);
        Assert.False(back.IvJump);
        Assert.Equal(2, back.IvJumpPoints);
        Assert.Equal(new[] { "NIFTY", "SENSEX" }, back.Underlyings);

        var partial = ChainAlertSettings.Parse("""{"oiSurge":false}""", out problem);
        Assert.Null(problem);
        Assert.False(partial.OiSurge);
        Assert.True(partial.BandBreak);
        Assert.Equal(15, partial.OiSurgeMinutes);
    }

    [Fact]
    public void Settings_that_do_not_parse_are_the_defaults_and_say_so()
    {
        var settings = ChainAlertSettings.Parse("{not json", out var problem);

        Assert.NotNull(problem);
        Assert.Equal(ChainAlertSettings.Default.IvJumpPoints, settings.IvJumpPoints);
    }

    [Fact]
    public void Thresholds_out_of_range_are_brought_into_it()
    {
        var settings = (ChainAlertSettings.Default with { IvJumpPoints = 0, OiSurgeStrikes = 500, RecorderStallMinutes = 0, OiSurgePercent = double.NaN }).Normalised();

        Assert.Equal(0.25, settings.IvJumpPoints);
        Assert.Equal(30, settings.OiSurgeStrikes);
        Assert.Equal(2, settings.RecorderStallMinutes);
        Assert.Equal(25, settings.OiSurgePercent);
    }

    [Fact]
    public void OI_reads_in_lakh()
    {
        Assert.Equal("12.3 L", ChainAlertScanner.Lakh(1_230_000));
        Assert.Equal("45,000", ChainAlertScanner.Lakh(45_000));
    }
}
