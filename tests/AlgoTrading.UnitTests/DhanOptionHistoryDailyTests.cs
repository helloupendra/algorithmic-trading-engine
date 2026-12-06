using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.ValueObjects;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The evening's import of index option minutes (6 Dec 2026): option_history_bars had
/// ended on 16 Sep because only a manual import ever filled it.
/// </summary>
public class DhanOptionHistoryDailyTests
{
    private static readonly TimeSpan HalfAnHour = TimeSpan.FromMinutes(30);

    [Fact]
    public void Nothing_is_due_in_the_session_or_until_half_an_hour_after_the_close()
    {
        // Monday 7 Dec 2026, the first 15:45 derivatives close.
        Assert.Null(DhanOptionHistoryDaily.Due(At(7, 12, 0), Nse, HalfAnHour, 10, null));
        Assert.Null(DhanOptionHistoryDaily.Due(At(7, 16, 10), Nse, HalfAnHour, 10, null));
        // Nor from 45 minutes before the next open.
        Assert.Null(DhanOptionHistoryDaily.Due(At(8, 8, 40), Nse, HalfAnHour, 10, null));
    }

    [Fact]
    public void After_the_close_the_last_ten_trading_days_are_due_ending_today()
    {
        var due = DhanOptionHistoryDaily.Due(At(7, 16, 15), Nse, HalfAnHour, 10, null);

        // 7, 4, 3, 2, 1 Dec and 30, 27, 26, 25, 24 Nov.
        Assert.Equal((new DateOnly(2026, 11, 24), Dec(7)), due);
    }

    [Fact]
    public void A_day_imported_whole_is_not_asked_for_again_until_the_next_close()
    {
        Assert.Null(DhanOptionHistoryDaily.Due(At(7, 20, 0), Nse, HalfAnHour, 10, Dec(7)));
        Assert.Null(DhanOptionHistoryDaily.Due(At(8, 7, 0), Nse, HalfAnHour, 10, Dec(7)));
        Assert.Equal(Dec(8), DhanOptionHistoryDaily.Due(At(8, 16, 15), Nse, HalfAnHour, 10, Dec(7))!.Value.To);
    }

    [Fact]
    public void At_a_weekend_the_last_session_is_due_and_a_holiday_is_no_session()
    {
        // Sunday 6 Dec, nothing imported yet: through Friday the 4th.
        Assert.Equal(Dec(4), DhanOptionHistoryDaily.Due(At(6, 20, 0), Nse, HalfAnHour, 10, null)!.Value.To);
        // Christmas: through the 24th, and the holiday is not counted among the ten.
        var due = DhanOptionHistoryDaily.Due(At(25, 12, 0), Nse, HalfAnHour, 10, null)!.Value;
        Assert.Equal(Dec(24), due.To);
        Assert.Equal(Dec(11), due.From);
    }

    [Fact]
    public void Asks_for_the_series_the_Lab_reads_one_import_an_underlying()
    {
        var requests = DhanOptionHistoryDaily.Requests(new[] { "nifty", "BANKNIFTY", " SENSEX ", "NIFTY" }, 10, Dec(1), Dec(4));

        Assert.Equal(new[] { "NIFTY", "BANKNIFTY", "SENSEX" }, requests.Select(r => r.Underlying));
        var nifty = requests[0];
        Assert.Equal((Dec(1), Dec(4)), (nifty.From, nifty.To));
        Assert.Equal(Enumerable.Range(-10, 21), nifty.StrikeOffsets);
        Assert.Equal(new[] { "CE", "PE" }, nifty.OptionTypes);
        Assert.Equal(("WEEK", 1, "1"), (nifty.ExpiryFlag, nifty.ExpiryCode, nifty.Interval));
        Assert.Equal(42, nifty.Series.Count);
        Assert.All(nifty.Series, s => Assert.Equal("1m", s.Resolution));
    }

    [Fact]
    public void Strikes_beyond_what_Dhan_serves_are_not_asked_for()
    {
        var request = Assert.Single(DhanOptionHistoryDaily.Requests(new[] { "NIFTY" }, 25, Dec(1), Dec(1)));
        Assert.Equal(-DhanRollingOptions.MaxStrikeOffset, request.StrikeOffsets.Min());
        Assert.Equal(DhanRollingOptions.MaxStrikeOffset, request.StrikeOffsets.Max());
    }

    [Fact]
    public void Sorts_out_the_names_Dhan_has_no_expired_options_for()
    {
        var (known, unknown) = DhanOptionHistoryDaily.Sort(new[] { "NIFTY", "reliance", "SENSEX" });
        Assert.Equal(new[] { "NIFTY", "SENSEX" }, known);
        Assert.Equal(new[] { "RELIANCE" }, unknown);
    }

    [Fact]
    public void Only_imports_that_all_completed_with_no_failed_window_are_whole()
    {
        Assert.True(DhanOptionHistoryDaily.Whole(new[] { ("completed", 0), ("completed", 0) }));
        Assert.False(DhanOptionHistoryDaily.Whole(new[] { ("completed", 0), ("completed", 2) }));
        Assert.False(DhanOptionHistoryDaily.Whole(new[] { ("completed", 0), ("failed", 0) }));
        Assert.False(DhanOptionHistoryDaily.Whole(new[] { ("cancelled", 0) }));
    }

    [Fact]
    public void The_worker_does_nothing_while_switched_off()
    {
        var (worker, jobs) = Worker(new DhanOptionHistoryDailySettings { Enabled = false });
        worker.Tick(At(7, 16, 15));
        Assert.Empty(jobs.All());
    }

    [Fact]
    public void The_worker_queues_an_evening_once_and_asks_again_only_after_the_next_close()
    {
        var (worker, jobs) = Worker(new DhanOptionHistoryDailySettings { Enabled = true, Underlyings = "NIFTY,SENSEX,RELIANCE" });

        worker.Tick(At(7, 16, 0));
        Assert.Empty(jobs.All());

        worker.Tick(At(7, 16, 15));
        var evening = jobs.All();
        Assert.Equal(new[] { "NIFTY", "SENSEX" }, evening.Select(j => j.Request.Underlying).OrderBy(u => u == "SENSEX"));
        Assert.All(evening, j => Assert.Equal((new DateOnly(2026, 11, 24), Dec(7)), (j.Request.From, j.Request.To)));

        // Running: nothing more is queued.
        worker.Tick(At(7, 16, 20));
        Assert.Equal(2, jobs.All().Count);

        foreach (var job in evening) job.Finish("completed");
        worker.Tick(At(7, 16, 40));
        worker.Tick(At(7, 21, 0));
        worker.Tick(At(8, 7, 0));
        Assert.Equal(2, jobs.All().Count);

        worker.Tick(At(8, 16, 15));
        Assert.Equal(4, jobs.All().Count);
        Assert.Equal(2, jobs.All().Count(j => j.Request.To == Dec(8)));
    }

    [Fact]
    public void An_evening_that_did_not_complete_is_tried_again_half_an_hour_later()
    {
        var (worker, jobs) = Worker(new DhanOptionHistoryDailySettings { Enabled = true, Underlyings = "NIFTY" });

        worker.Tick(At(7, 16, 15));
        Assert.Single(jobs.All()).Finish("failed", "Dhan is not signed in.");
        worker.Tick(At(7, 16, 16));   // settles it as not whole

        worker.Tick(At(7, 16, 30));
        Assert.Single(jobs.All());
        worker.Tick(At(7, 16, 47));
        Assert.Equal(2, jobs.All().Count);
        Assert.All(jobs.All(), j => Assert.Equal(Dec(7), j.Request.To));
    }

    private static (DhanOptionHistoryDailyWorker Worker, DhanOptionHistoryJobs Jobs) Worker(DhanOptionHistoryDailySettings daily)
    {
        var jobs = new DhanOptionHistoryJobs();
        var worker = new DhanOptionHistoryDailyWorker(
            jobs, new NseSessions(), new SettingsMonitor(new DhanSettings { OptionHistoryDaily = daily }),
            NullLogger<DhanOptionHistoryDailyWorker>.Instance);
        return (worker, jobs);
    }

    private static DateTime Ist(DateOnly day, int hour, int minute) =>
        DateTime.SpecifyKind(IstTime.FromIst(day.ToDateTime(new TimeOnly(hour, minute))), DateTimeKind.Utc);

    private static DateOnly Dec(int day) => new(2026, 12, day);

    private static DateTime At(int day, int hour, int minute) => Ist(Dec(day), hour, minute);

    private static bool Trades(DateOnly day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && day != Dec(25);

    /// <summary>NSE F&amp;O sessions of Nov–Dec 2026: weekdays, Christmas a holiday, the 15:45 close from 7 Dec.</summary>
    private static DhanSessionDay Nse(DateOnly day) => new(
        Trades(day),
        Ist(day, 9, 15),
        DateTime.SpecifyKind(IstTime.FromIst(day.ToDateTime(EquityMarketHours.DerivativesCloseOn(day))), DateTimeKind.Utc));

    private sealed class NseSessions : IMarketSessionService
    {
        public MarketSessionInfo GetSessionInfo(DateTime utcNow, string exchange, string segment)
        {
            var s = Nse(IstTime.DateOf(utcNow));
            return new MarketSessionInfo
            {
                Exchange = exchange,
                Segment = segment,
                UtcNow = utcNow,
                IsTradingDay = s.IsTradingDay,
                SessionOpenUtc = s.OpenUtc,
                SessionCloseUtc = s.CloseUtc,
            };
        }

        public bool IsMarketOpen(DateTime utcNow, string exchange, string segment) => false;

        public DateTime GetNextMarketOpenUtc(DateTime utcNow, string exchange, string segment) => utcNow;
    }

    private sealed class SettingsMonitor(DhanSettings value) : IOptionsMonitor<DhanSettings>
    {
        public DhanSettings CurrentValue => value;
        public DhanSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<DhanSettings, string?> listener) => null;
    }
}
