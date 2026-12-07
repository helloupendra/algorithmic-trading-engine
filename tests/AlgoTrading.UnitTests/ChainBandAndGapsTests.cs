using AlgoTrading.Infrastructure.Services.ChainMetrics;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The straddle band against the days the research worked through, and the
/// gap report's reading of a day's captures: a missing stretch, a late capture,
/// a thin chain and a recorder that has gone quiet.
/// </summary>
public class ChainBandAndGapsTests
{
    // ------------------------------------------------------------- the band

    [Fact]
    public void The_band_of_7_Dec_2026_matches_the_report()
    {
        // NIFTY 25,721.30 at 09:30, the 25,700 straddle 239.85 at its last
        // trades, one session to the 8 Dec expiry: E = 167.9, band 25,449 to 25,993.
        var band = StraddleBand.From(25_721.30m, 239.85m, sessionsToExpiry: 1)!.Value;

        Assert.Equal(167.86m, Math.Round(band.ExpectedMove, 2));
        Assert.Equal(25_449m, Math.Round(band.Lower));
        Assert.Equal(25_993m, Math.Round(band.Upper));
        Assert.Null(band.WideUpper);
    }

    [Fact]
    public void A_holiday_before_expiry_is_not_a_session_and_E_counts_only_sessions()
    {
        // 11 Sep 2026: 14 Sep was a holiday, so one session was left to the
        // 15 Sep expiry. Straddle 209.4: E = 146.6 and the band 23,258 +/- 237.
        var holidays = new HashSet<DateOnly> { new(2026, 9, 14) };
        int n = StraddleBand.SessionsToExpiry(new DateOnly(2026, 9, 11), new DateOnly(2026, 9, 15),
            d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !holidays.Contains(d));

        Assert.Equal(1, n);
        var band = StraddleBand.From(23_258m, 209.4m, n)!.Value;
        Assert.Equal(146.5m, Math.Round(band.ExpectedMove, 1));
        Assert.Equal(237m, Math.Round(band.Upper - band.Center));
    }

    [Fact]
    public void On_expiry_day_E_is_the_straddle_and_the_wider_band_is_drawn_too()
    {
        // 8 Sep 2026, an expiry: straddle 106.1, band +/- 171 (and +/- 209 at 1.97).
        int n = StraddleBand.SessionsToExpiry(new DateOnly(2026, 9, 8), new DateOnly(2026, 9, 8), _ => true);
        var band = StraddleBand.From(24_800m, 106.1m, n)!.Value;

        Assert.Equal(0, n);
        Assert.Equal(106.1m, band.ExpectedMove);
        Assert.Equal(171.88m, Math.Round(band.Upper - band.Center, 2));
        Assert.Equal(Math.Round(24_800m + 1.97m * 106.1m, 2), Math.Round(band.WideUpper!.Value, 2));
        Assert.Equal(Math.Round(24_800m - 1.97m * 106.1m, 2), Math.Round(band.WideLower!.Value, 2));
    }

    [Fact]
    public void No_spot_or_no_straddle_is_no_band()
    {
        Assert.Null(StraddleBand.From(0m, 200m, 1));
        Assert.Null(StraddleBand.From(25_000m, 0m, 1));
        Assert.Null(StraddleBand.From(25_000m, 200m, -1));
    }

    [Fact]
    public void A_price_is_above_below_or_inside_the_band()
    {
        var band = StraddleBand.From(25_721.30m, 239.85m, 1)!.Value;
        Assert.Equal(1, StraddleBand.Side(band, 26_000m));
        Assert.Equal(-1, StraddleBand.Side(band, 25_400m));
        Assert.Equal(0, StraddleBand.Side(band, 25_921.20m));
    }

    // ------------------------------------------------------------- the gaps

    private static readonly DateTime Open = new(2026, 12, 7, 3, 45, 0, DateTimeKind.Utc);   // 09:15 IST
    private static readonly DateTime Close = new(2026, 12, 7, 10, 15, 0, DateTimeKind.Utc); // 15:45 IST
    private static readonly TimeSpan Stale = TimeSpan.FromMinutes(3);

    /// <summary>A capture at :32 of every minute from <paramref name="from"/> to <paramref name="to"/> IST, both included.</summary>
    private static IEnumerable<(DateTime, int)> Every(string from, string to, int strikes = 258)
    {
        var start = Ist(from);
        var end = Ist(to);
        for (var t = start; t <= end; t = t.AddMinutes(1)) yield return (t.AddSeconds(32), strikes);
    }

    private static DateTime Ist(string hhmm)
    {
        var parts = hhmm.Split(':');
        return Open.AddMinutes((int.Parse(parts[0]) * 60 + int.Parse(parts[1])) - (9 * 60 + 15));
    }

    [Fact]
    public void A_full_day_has_nothing_to_report()
    {
        var report = ChainRecordingGaps.Analyse(Open, Close, Every("09:15", "15:44").ToList(), Close.AddHours(2), Stale);

        Assert.Equal(390, report.ExpectedMinutes);
        Assert.Equal(390, report.RecordedMinutes);
        Assert.Equal(0, report.MissingMinutes);
        Assert.Empty(report.Windows);
        Assert.Equal(258, report.TypicalStrikes);
    }

    [Fact]
    public void A_missing_stretch_is_named_with_its_first_and_last_minute()
    {
        var captures = Every("09:15", "10:41").Concat(Every("11:16", "15:44")).ToList();

        var report = ChainRecordingGaps.Analyse(Open, Close, captures, Close.AddHours(2), Stale);

        var gap = Assert.Single(report.Windows);
        Assert.Equal(ChainRecordingGaps.Missing, gap.Kind);
        Assert.Equal(Ist("10:42"), gap.FromUtc);
        Assert.Equal(Ist("11:15"), gap.ToUtc);
        Assert.Equal(34, gap.Minutes);
        Assert.Equal(34, report.MissingMinutes);
    }

    [Fact]
    public void One_capture_landing_late_in_its_minute_is_not_a_gap_but_is_counted()
    {
        var captures = Every("09:15", "15:44").Where(c => c.Item1 < Ist("12:00") || c.Item1 >= Ist("12:01")).ToList();

        var report = ChainRecordingGaps.Analyse(Open, Close, captures, Close.AddHours(2), Stale);

        Assert.Empty(report.Windows);
        Assert.Equal(1, report.MissingMinutes);
    }

    [Fact]
    public void A_day_with_no_capture_is_one_missing_stretch_from_open_to_close()
    {
        var report = ChainRecordingGaps.Analyse(Open, Close, [], Close.AddHours(2), Stale);

        var gap = Assert.Single(report.Windows);
        Assert.Equal(Ist("09:15"), gap.FromUtc);
        Assert.Equal(Ist("15:44"), gap.ToUtc);
        Assert.Equal(390, report.MissingMinutes);
        Assert.Null(report.TypicalStrikes);
    }

    [Fact]
    public void Captures_with_far_fewer_strikes_than_usual_are_a_thin_stretch()
    {
        var captures = Every("09:15", "12:29")
            .Concat(Every("12:30", "12:32", strikes: 120))
            .Concat(Every("12:33", "15:44"))
            .ToList();

        var report = ChainRecordingGaps.Analyse(Open, Close, captures, Close.AddHours(2), Stale);

        var thin = Assert.Single(report.Windows);
        Assert.Equal(ChainRecordingGaps.Thin, thin.Kind);
        Assert.Equal(Ist("12:30"), thin.FromUtc);
        Assert.Equal(Ist("12:32"), thin.ToUtc);
        Assert.Equal(3, thin.Minutes);
        Assert.Equal(120, thin.Strikes);
        Assert.Equal(0, report.MissingMinutes);
    }

    [Fact]
    public void A_recorder_quiet_for_longer_than_it_should_be_in_an_open_session_is_stalled_since_its_last_capture()
    {
        var now = Ist("14:10").AddSeconds(5);
        var report = ChainRecordingGaps.Analyse(Open, Close, Every("09:15", "14:02").ToList(), now, Stale);

        Assert.Equal(Ist("14:02").AddSeconds(32), report.StalledSinceUtc);
        var stalled = Assert.Single(report.Windows);
        Assert.Equal(ChainRecordingGaps.Stalled, stalled.Kind);
        Assert.Equal(Ist("14:03"), stalled.FromUtc);
        Assert.Equal(Ist("14:10"), stalled.ToUtc);
    }

    [Fact]
    public void Minutes_not_yet_owed_in_an_open_session_are_neither_missing_nor_stalled()
    {
        var now = Ist("11:00").AddSeconds(40);
        var report = ChainRecordingGaps.Analyse(Open, Close, Every("09:15", "11:00").ToList(), now, Stale);

        Assert.Null(report.StalledSinceUtc);
        Assert.Empty(report.Windows);
        Assert.Equal(0, report.MissingMinutes);
        Assert.Equal(102, report.ExpectedMinutes);
    }

    [Fact]
    public void Consecutive_history_minutes_read_as_one_window()
    {
        var minutes = new[] { Ist("09:16"), Ist("09:17"), Ist("09:18"), Ist("10:00") };

        var runs = ChainMetricsReader.Runs(minutes, "history");

        Assert.Equal(2, runs.Count);
        Assert.Equal(3, runs[0].Minutes);
        Assert.Equal(Ist("09:18"), runs[0].ToUtc);
        Assert.Equal(1, runs[1].Minutes);
    }

    [Fact]
    public void The_strike_step_is_the_commonest_gap()
    {
        Assert.Equal(50, ChainMetricsReader.StrikeStep([25_600, 25_650, 25_700, 25_800, 25_850, 25_900]));
        Assert.Equal(1, ChainMetricsReader.StrikeStep([25_600]));
    }
}
