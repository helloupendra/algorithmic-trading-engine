using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Services.ChainMetrics;
using Microsoft.EntityFrameworkCore;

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

    // ------------------------------------------------------ the band, read

    [Fact]
    public async Task The_band_reads_the_straddle_at_the_strike_nearest_the_index_at_09_30()
    {
        // 7 Dec 2026: NIFTY's 09:29 bar closed at 25,721.30 while the 09:29:29
        // capture's own spot said 25,741.95, which rounds to the 25,750 strike.
        // The study took the 25,700 straddle at its last trades, 239.85.
        await using var db = Db();
        db.OptionChainMinutes.Add(Minute(spot: 25_741.95m, spotAtm: 25_750m, straddle: 230.75m));
        db.LiveBars.Add(new LiveBar
        {
            Symbol = "NSE:NIFTY50-INDEX", Resolution = "1m", BarStartUtc = Ist(9, 29), Open = 25_730m, High = 25_745m,
            Low = 25_715m, Close = 25_721.30m, TickCount = 60, UpdatedUtc = Ist(9, 30), SourceKey = "dhan",
        });
        Leg(db, 25_650m, "CE", 182.10m); Leg(db, 25_650m, "PE", 66.40m);
        Leg(db, 25_700m, "CE", 153.30m); Leg(db, 25_700m, "PE", 86.55m);
        Leg(db, 25_750m, "CE", 130.00m); Leg(db, 25_750m, "PE", 100.75m);
        Leg(db, 25_800m, "CE", 109.20m); Leg(db, 25_800m, "PE", 128.90m);
        await db.SaveChangesAsync();

        var band = await Reader(db).GetBandAsync("NIFTY", new DateOnly(2026, 12, 7));

        Assert.Equal("set", band.State);
        Assert.Equal(25_721.30m, band.SpotAtSet);
        Assert.Equal("bar", band.SpotBasis);
        Assert.Equal(25_700m, band.AtmStrike);
        Assert.Equal(239.85m, band.Straddle);
        Assert.Equal(1, band.SessionsToExpiry);
        Assert.Equal(167.86m, band.ExpectedMove);
        Assert.Equal(25_449m, Math.Round(band.Lower!.Value));
        Assert.Equal(25_993m, Math.Round(band.Upper!.Value));
    }

    [Fact]
    public async Task A_minute_with_no_capture_behind_it_keeps_its_own_straddle()
    {
        // A minute filled from the option history has no capture to read the
        // legs from: the straddle it was stored with stands.
        await using var db = Db();
        db.OptionChainMinutes.Add(Minute(spot: 25_741.95m, spotAtm: 25_750m, straddle: 230.75m, source: OptionChainMinute.HistorySource));
        await db.SaveChangesAsync();

        var band = await Reader(db).GetBandAsync("NIFTY", new DateOnly(2026, 12, 7));

        Assert.Equal("set", band.State);
        Assert.Equal("capture", band.SpotBasis);
        Assert.Equal(25_750m, band.AtmStrike);
        Assert.Equal(230.75m, band.Straddle);
    }

    private static readonly DateOnly Expiry = new(2026, 12, 8);
    private static readonly DateTime Capture0929 = Ist(9, 29).AddSeconds(29);

    private static OptionChainMinute Minute(decimal spot, decimal spotAtm, decimal straddle, string source = "dhan") => new()
    {
        Underlying = "NIFTY", ExpiryDate = Expiry, MinuteUtc = Ist(9, 29), CapturedUtc = Capture0929, Source = source,
        SpotPrice = spot, Forward = spot + 13m, ForwardBasis = "parity", ForwardStrikes = 3, YearsToExpiry = 1.25 / 365,
        AtmStrike = spotAtm, SpotAtmStrike = spotAtm, SpotStraddleLtp = straddle, StraddlePrice = straddle,
        StrikeCount = 4, PricedStrikeCount = 4,
    };

    private static void Leg(TradingDbContext db, decimal strike, string type, decimal last) =>
        db.OptionChainSnapshots.Add(new OptionChainSnapshot
        {
            Underlying = "NIFTY", ExpiryDate = Expiry, StrikePrice = strike, OptionType = type,
            Symbol = $"NSE:NIFTY{Expiry:yyMMdd}{strike:0}{type}", CapturedUtc = Capture0929, SpotPrice = 25_741.95m,
            LastTradedPrice = last, OpenInterest = 1_000, OpenInterestAtOpen = 900, SourceKey = "dhan",
        });

    private static ChainMetricsReader Reader(TradingDbContext db) =>
        new(db, new OptionChainService(db), time: new FixedClock(Ist(12, 0)));

    private static DateTime Ist(int hour, int minute) =>
        new DateTime(2026, 12, 7, hour, minute, 0, DateTimeKind.Utc).AddMinutes(-330);

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private static TradingDbContext Db() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"chain-band-{Guid.NewGuid():N}").Options);
}
