using System.Text.Json;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The five-year stock backfill's rules: the two-day windows Dhan answers, the
/// monthly expiries that name each bar's contract, the resume rule and the empty
/// answers it keeps, the market-hours pause, the daily budget, and the rate
/// gate's background lane.
/// </summary>
public class DhanStockBackfillTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private static readonly DhanBackfillStock Tcs = new("TCS", new DhanInstrument("NSE_EQ", 11536, "EQUITY"));
    private static readonly DhanBackfillStock Sbin = new("SBIN", new DhanInstrument("NSE_EQ", 3045, "EQUITY"));

    private static bool Weekday(DateOnly d) => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    private static IEnumerable<DateOnly> Days(DateOnly from, DateOnly to, Func<DateOnly, bool>? trading = null)
    {
        for (var d = from; d <= to; d = d.AddDays(1))
            if ((trading ?? Weekday)(d)) yield return d;
    }

    // ---- windows -----------------------------------------------------------

    [Fact]
    public void A_week_is_three_requests_monday_with_tuesday_wednesday_with_thursday_and_friday_alone()
    {
        var windows = DhanStockOptionHistory.Windows(Days(D(2025, 11, 3), D(2025, 11, 9)));

        Assert.Equal(new[] { (D(2025, 11, 3), D(2025, 11, 4)), (D(2025, 11, 5), D(2025, 11, 6)), (D(2025, 11, 7), D(2025, 11, 7)) }, windows);
    }

    [Fact]
    public void Windows_cover_every_trading_day_once_and_never_span_more_than_two_calendar_days()
    {
        var holiday = D(2025, 11, 4);
        var days = Days(D(2025, 10, 1), D(2025, 12, 31), d => Weekday(d) && d != holiday).ToList();

        var windows = DhanStockOptionHistory.Windows(days);

        Assert.All(windows, w => Assert.InRange(w.To.DayNumber - w.From.DayNumber, 0, 1));
        Assert.Equal(days, windows.SelectMany(w => w.From == w.To ? new[] { w.From } : new[] { w.From, w.To }));
        // A holiday leaves the day before it alone and starts a new pair after it.
        Assert.Contains((D(2025, 11, 3), D(2025, 11, 3)), windows);
        Assert.Contains((D(2025, 11, 5), D(2025, 11, 6)), windows);
    }

    // ---- expiries ----------------------------------------------------------

    [Theory]
    [InlineData(2023, 3, "2023-03-29")]   // Thu 30 Mar 2023 was a holiday (Ram Navami)
    [InlineData(2024, 3, "2024-03-28")]
    [InlineData(2025, 4, "2025-04-24")]   // not 30 Apr, the weekly moved forward from the 1 May holiday
    [InlineData(2025, 8, "2025-08-28")]   // the last Thursday month
    [InlineData(2025, 9, "2025-09-30")]   // the first last-Tuesday month
    [InlineData(2026, 11, "2026-11-23")]  // Tue 24 Nov 2026 is a holiday: the listed contracts expire on the 23rd
    [InlineData(2026, 12, "2026-12-29")]
    public void The_monthly_expiry_is_the_last_thursday_then_from_september_2025_the_last_tuesday_moved_back_over_holidays(int y, int m, string expected)
    {
        var holidays = new HashSet<DateOnly> { D(2023, 3, 30), D(2025, 5, 1), D(2026, 11, 24) };

        var expiry = DhanStockOptionHistory.MonthlyExpiry(y, m, d => Weekday(d) && !holidays.Contains(d));

        Assert.Equal(DateOnly.Parse(expected), expiry);
    }

    [Fact]
    public void Code_one_on_an_expiry_day_is_that_days_contract_and_the_next_day_the_next_months()
    {
        DateOnly Monthly(int y, int m) => DhanStockOptionHistory.MonthlyExpiry(y, m, Weekday);

        // Tue 25 Nov 2025 was November's expiry: Dhan's code 1 closed at 0.15 that afternoon.
        Assert.Equal(D(2025, 11, 25), DhanStockOptionHistory.ExpiryOn(D(2025, 11, 25), 1, Monthly));
        Assert.Equal(D(2025, 12, 30), DhanStockOptionHistory.ExpiryOn(D(2025, 11, 26), 1, Monthly));
        Assert.Equal(D(2025, 12, 30), DhanStockOptionHistory.ExpiryOn(D(2025, 11, 25), 2, Monthly));
        Assert.Equal(D(2026, 1, 27), DhanStockOptionHistory.ExpiryOn(D(2025, 11, 26), 2, Monthly));
        Assert.Equal(D(2021, 12, 30), DhanStockOptionHistory.ExpiryOn(D(2021, 12, 9), 1, Monthly));
    }

    // ---- request and answer --------------------------------------------------

    [Fact]
    public void The_request_names_the_stock_option_series_over_two_days_with_to_date_inclusive()
    {
        var body = JsonSerializer.SerializeToElement(DhanStockOptionHistory.Request(Tcs.Equity, 2, -3, "PE", D(2025, 11, 3), D(2025, 11, 4)));

        Assert.Equal("NSE_FNO", body.GetProperty("exchangeSegment").GetString());
        Assert.Equal("OPTSTK", body.GetProperty("instrument").GetString());
        Assert.Equal(11536, body.GetProperty("securityId").GetInt64());
        Assert.Equal("MONTH", body.GetProperty("expiryFlag").GetString());
        Assert.Equal(2, body.GetProperty("expiryCode").GetInt32());
        Assert.Equal("ATM-3", body.GetProperty("strike").GetString());
        Assert.Equal("PUT", body.GetProperty("drvOptionType").GetString());
        Assert.Equal("1", body.GetProperty("interval").GetString());
        Assert.Equal("2025-11-03", body.GetProperty("fromDate").GetString());
        Assert.Equal("2025-11-04", body.GetProperty("toDate").GetString());
    }

    [Fact]
    public void A_third_day_or_a_fourth_strike_is_never_asked_dhan_refuses_or_answers_nothing()
    {
        Assert.Throws<ArgumentException>(() => DhanStockOptionHistory.Request(Tcs.Equity, 1, 0, "CE", D(2025, 11, 3), D(2025, 11, 5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => DhanStockOptionHistory.Request(Tcs.Equity, 1, 4, "CE", D(2025, 11, 3), D(2025, 11, 3)));
        Assert.Equal(14, DhanStockOptionHistory.Series(3).Count);
        Assert.Equal(14, DhanStockOptionHistory.Series(10).Count);
        Assert.Equal(new[] { (0, "CE"), (0, "PE") }, DhanStockOptionHistory.Series(3).Take(2));
    }

    private static long Epoch(DateOnly day, int h, int m) => new DateTimeOffset(DhanTestKit.Ist(day, h, m), TimeSpan.Zero).ToUnixTimeSeconds();

    private static JsonElement Answer(string side, params (DateOnly Day, int H, int M, decimal Strike, decimal Close)[] bars)
    {
        var block = new
        {
            timestamp = bars.Select(b => Epoch(b.Day, b.H, b.M)).ToArray(),
            open = bars.Select(b => b.Close).ToArray(),
            high = bars.Select(b => b.Close).ToArray(),
            low = bars.Select(b => b.Close).ToArray(),
            close = bars.Select(b => b.Close).ToArray(),
            volume = bars.Select(_ => 100).ToArray(),
            oi = bars.Select(_ => 5000).ToArray(),
            iv = bars.Select(_ => 20.5).ToArray(),
            strike = bars.Select(b => b.Strike).ToArray(),
            spot = bars.Select(_ => 3130.5).ToArray(),
        };
        return JsonSerializer.SerializeToElement(new { data = side == "ce" ? new { ce = (object?)block, pe = (object?)null } : new { ce = (object?)null, pe = (object?)block } });
    }

    [Fact]
    public void Each_bar_is_stored_under_its_own_contract_the_strike_it_had_and_its_days_expiry()
    {
        DateOnly Monthly(int y, int m) => DhanStockOptionHistory.MonthlyExpiry(y, m, Weekday);
        var root = Answer("ce", (D(2025, 11, 25), 9, 15, 3140m, 7.3m), (D(2025, 11, 25), 15, 29, 3120m, 0.15m), (D(2025, 11, 26), 9, 15, 3140m, 73m),
            (D(2025, 11, 27), 9, 15, 3140m, 70m));

        var rows = DhanStockOptionHistory.Parse(root, "TCS", 1, 0, "CE", D(2025, 11, 25), D(2025, 11, 26),
            day => DhanStockOptionHistory.ExpiryOn(day, 1, Monthly));

        Assert.Equal(new[] { "NSE:TCS25NOV3140CE", "NSE:TCS25NOV3120CE", "NSE:TCS25DEC3140CE" }, rows.Select(r => r.Symbol));
        Assert.Equal(new[] { D(2025, 11, 25), D(2025, 11, 25), D(2025, 12, 30) }, rows.Select(r => r.ExpiryDate));
        Assert.All(rows, r => Assert.Equal("1m", r.Resolution));
        Assert.All(rows, r => Assert.Equal(5000, r.OpenInterest));
        Assert.All(rows, r => Assert.Equal("TCS", r.Underlying));
        Assert.Equal(0.15m, rows[1].Close);
    }

    [Fact]
    public async Task A_stock_whose_atm_call_and_put_answer_nothing_is_not_asked_for_its_wings()
    {
        var asked = new List<JsonElement>();
        Task<JsonDocument> Post(object body, CancellationToken _)
        {
            asked.Add(JsonSerializer.SerializeToElement(body));
            return Task.FromResult(JsonDocument.Parse("""{"data":{"ce":{"timestamp":[],"open":[],"high":[],"low":[],"close":[],"strike":[]},"pe":null}}"""));
        }

        var unit = new DhanStockOptionUnit(Tcs, 1, D(2022, 6, 1), D(2022, 6, 2));
        var rows = await DhanStockBackfillWorker.FetchUnitAsync(Post, unit, DhanStockOptionHistory.Series(3), (d, _) => D(2022, 6, 30), default);

        Assert.Empty(rows);
        Assert.Equal(new[] { ("ATM", "CALL"), ("ATM", "PUT") },
            asked.Select(a => (a.GetProperty("strike").GetString()!, a.GetProperty("drvOptionType").GetString()!)));
    }

    [Fact]
    public async Task A_stock_with_options_is_asked_all_fourteen_series_and_one_row_kept_per_contract_minute()
    {
        var asked = 0;
        Task<JsonDocument> Post(object body, CancellationToken _)
        {
            asked++;
            var e = JsonSerializer.SerializeToElement(body);
            string side = e.GetProperty("drvOptionType").GetString() == "PUT" ? "pe" : "ce";
            // Every series answers the same strike: the parser keeps one row per contract and minute.
            return Task.FromResult(JsonDocument.Parse(Answer(side, (D(2022, 6, 1), 9, 15, 3350m, 40m)).GetRawText()));
        }

        var unit = new DhanStockOptionUnit(Tcs, 1, D(2022, 6, 1), D(2022, 6, 2));
        var rows = await DhanStockBackfillWorker.FetchUnitAsync(Post, unit, DhanStockOptionHistory.Series(3), (d, _) => D(2022, 6, 30), default);

        Assert.Equal(14, asked);
        Assert.Equal(new[] { "NSE:TCS22JUN3350CE", "NSE:TCS22JUN3350PE" }, rows.Select(r => r.Symbol).Order());
    }

    // ---- resume ------------------------------------------------------------

    [Fact]
    public void A_unit_stored_for_every_trading_day_is_skipped_and_one_missing_a_day_is_asked_again()
    {
        var window = (D(2025, 11, 25), D(2025, 11, 26));
        var days = new[] { D(2025, 11, 25), D(2025, 11, 26) };
        DateOnly ExpiryOn(DateOnly day, int code) =>
            DhanStockOptionHistory.ExpiryOn(day, code, (y, m) => DhanStockOptionHistory.MonthlyExpiry(y, m, Weekday));
        var present = new HashSet<(string, DateOnly, DateOnly)>
        {
            // TCS code 1: November's contract on the 25th, December's on the 26th: whole.
            ("TCS", D(2025, 11, 25), D(2025, 11, 25)), ("TCS", D(2025, 12, 30), D(2025, 11, 26)),
            // SBIN code 1: only the 25th.
            ("SBIN", D(2025, 11, 25), D(2025, 11, 25)),
        };

        var units = DhanStockBackfillPlan.Units(window, days, new[] { 1, 2 }, new[] { Sbin, Tcs }, ExpiryOn, present, new HashSet<(string, DateOnly)>());

        Assert.Equal(new[] { ("SBIN", 1), ("SBIN", 2), ("TCS", 2) }, units.Select(u => (u.Stock.Name, u.ExpiryCode)));
        Assert.All(units, u => Assert.Equal((window.Item1, window.Item2), (u.From, u.To)));
    }

    private static DateOnly ExpiryOn2021(DateOnly day, int code) =>
        DhanStockOptionHistory.ExpiryOn(day, code, (y, m) => DhanStockOptionHistory.MonthlyExpiry(y, m, Weekday));

    private static TradingDbContext Db(string name) =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(name).Options);

    [Fact]
    public async Task The_days_a_unit_answered_with_no_bars_are_kept_and_not_asked_again_after_a_restart()
    {
        // Thursday 9 and Friday 10 Dec 2021, code 1. TCS answered the 9th only; SBIN
        // had no options listed (as JIOFIN before its listing): nothing on either day.
        var window = (D(2021, 12, 9), D(2021, 12, 10));
        var days = new[] { D(2021, 12, 9), D(2021, 12, 10) };
        var tcs = new DhanStockOptionUnit(Tcs, 1, window.Item1, window.Item2);
        var sbin = new DhanStockOptionUnit(Sbin, 1, window.Item1, window.Item2);
        var tcsRows = DhanStockOptionHistory.Parse(Answer("ce", (D(2021, 12, 9), 9, 15, 3600m, 45.5m)), "TCS", 1, 0, "CE", window.Item1, window.Item2,
            d => ExpiryOn2021(d, 1));
        Assert.Equal(new[] { D(2021, 12, 10) }, DhanStockBackfillPlan.EmptyDays(tcs, tcsRows));
        Assert.Equal(days, DhanStockBackfillPlan.EmptyDays(sbin, []));

        string name = $"stock-backfill-empty-{Guid.NewGuid():N}";
        var asked = DhanTestKit.Ist(D(2026, 12, 8), 2, 0);
        await using (var db = Db(name))
        {
            var store = new DhanStockBackfillStore(db);
            await store.AddEmptyAsync(tcs, DhanStockBackfillPlan.EmptyDays(tcs, tcsRows), asked, default);
            await store.AddEmptyAsync(sbin, DhanStockBackfillPlan.EmptyDays(sbin, []), asked, default);
        }

        // A restart: a new context over the same database, and the window planned again.
        await using (var db = Db(name))
        {
            var empty = await new DhanStockBackfillStore(db).EmptyAsync(days, default);
            Assert.Equal(new[] { ("SBIN:1", D(2021, 12, 9)), ("SBIN:1", D(2021, 12, 10)), ("TCS:1", D(2021, 12, 10)) }, empty.Order());

            var present = new HashSet<(string, DateOnly, DateOnly)> { ("TCS", ExpiryOn2021(D(2021, 12, 9), 1), D(2021, 12, 9)) };
            Assert.Empty(DhanStockBackfillPlan.Units(window, days, new[] { 1 }, new[] { Sbin, Tcs }, ExpiryOn2021, present, empty));

            // Code 2 was never asked: its units still are.
            Assert.Equal(new[] { "SBIN", "TCS" },
                DhanStockBackfillPlan.Units(window, days, new[] { 1, 2 }, new[] { Sbin, Tcs }, ExpiryOn2021, present, empty).Select(u => u.Stock.Name));
        }
    }

    [Fact]
    public async Task An_empty_answer_from_before_the_day_was_over_is_asked_again()
    {
        // Friday 10 Dec 2021 alone. The backfill's range ends yesterday, so a day's
        // answer is final once the day is over: 00:00 IST on the 11th.
        var window = (D(2021, 12, 10), D(2021, 12, 10));
        var days = new[] { D(2021, 12, 10) };
        var sbin = new DhanStockOptionUnit(Sbin, 1, window.Item1, window.Item2);
        Assert.Equal(DhanTestKit.Ist(D(2021, 12, 11), 0, 0), DhanStockBackfillPlan.DueUtc(D(2021, 12, 10)));
        await using var db = Db($"stock-backfill-early-{Guid.NewGuid():N}");
        var store = new DhanStockBackfillStore(db);
        var none = new HashSet<(string, DateOnly, DateOnly)>();

        // Answered with no bars at 20:00 on the day itself: not final, asked again.
        await store.AddEmptyAsync(sbin, days, DhanTestKit.Ist(D(2021, 12, 10), 20, 0), default);
        Assert.Empty(await store.EmptyAsync(days, default));
        Assert.Single(DhanStockBackfillPlan.Units(window, days, new[] { 1 }, new[] { Sbin }, ExpiryOn2021, none, await store.EmptyAsync(days, default)));

        // Asked again after midnight and still empty: final, and the one row takes the new time.
        await store.AddEmptyAsync(sbin, days, DhanTestKit.Ist(D(2021, 12, 11), 1, 0), default);
        Assert.Equal(new[] { ("SBIN:1", D(2021, 12, 10)) }, await store.EmptyAsync(days, default));
        Assert.Empty(DhanStockBackfillPlan.Units(window, days, new[] { 1 }, new[] { Sbin }, ExpiryOn2021, none, await store.EmptyAsync(days, default)));
        Assert.Equal(1, await db.DhanEmptyAnswers.CountAsync());
    }

    [Fact]
    public void Candle_windows_are_complete_when_every_trading_day_has_bars()
    {
        var trading = new[] { D(2022, 1, 3), D(2022, 1, 4), D(2022, 1, 5) };

        Assert.True(DhanStockBackfillPlan.CandleWindowComplete(trading, trading.ToHashSet(), D(2022, 1, 1), D(2022, 1, 31)));
        Assert.False(DhanStockBackfillPlan.CandleWindowComplete(trading, new HashSet<DateOnly> { D(2022, 1, 3) }, D(2022, 1, 1), D(2022, 1, 31)));
        Assert.True(DhanStockBackfillPlan.CandleWindowComplete(trading, new HashSet<DateOnly>(), D(2022, 2, 1), D(2022, 2, 28)));
    }

    [Fact]
    public void The_cursor_survives_a_restart_and_starts_again_when_the_expiry_codes_change()
    {
        var cursor = new DhanStockBackfillCursor { OptionsDoneThrough = D(2022, 3, 4), Codes = "1,2", CandlesDoneThrough = D(2026, 12, 4) };
        cursor.Count(D(2026, 12, 8), 40);
        cursor.Count(D(2026, 12, 8), 2);

        var back = DhanStockBackfillCursor.Read(cursor.Write());

        Assert.Equal(D(2022, 3, 4), back.OptionsDoneThroughFor("1,2"));
        Assert.Null(back.OptionsDoneThroughFor("1"));
        Assert.Equal(D(2026, 12, 4), back.CandlesDoneThrough);
        Assert.Equal(42, back.RequestsOn(D(2026, 12, 8)));
        Assert.Equal(0, back.RequestsOn(D(2026, 12, 9)));
        back.Count(D(2026, 12, 9), 1);
        Assert.Equal(1, back.RequestsOn(D(2026, 12, 9)));
        Assert.Null(DhanStockBackfillCursor.Read("not json").OptionsDoneThrough);
    }

    /// <summary>NSE's full-day holidays from the calendar the API ships (SeedData/market_calendar.json).</summary>
    private static HashSet<DateOnly> SeededNseHolidays()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "AlgoTrading.Api", "SeedData", "market_calendar.json")))
            dir = dir.Parent;
        using var calendar = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "src", "AlgoTrading.Api", "SeedData", "market_calendar.json")));
        return calendar.RootElement.GetProperty("holidays").EnumerateArray()
            .Where(h => h.GetProperty("exchange").GetString() == "NSE" && h.GetProperty("closure").GetString() == "FullDay")
            .Select(h => DateOnly.ParseExact(h.GetProperty("date").GetString()!, "yyyy-MM-dd"))
            .ToHashSet();
    }

    [Fact]
    public void Kept_current_it_asks_every_trading_day_once_across_consecutive_days_a_weekend_and_a_holiday()
    {
        var holidays = SeededNseHolidays();
        Assert.Contains(D(2026, 12, 25), holidays);   // Christmas, a Friday
        bool Trading(DateOnly d) => Weekday(d) && !holidays.Contains(d);

        // Current through Friday 11 Dec 2026. Each night after midnight IST the range
        // ends yesterday. No run from the 22nd to the 24th (Dhan signed out, say): the
        // 25th catches up four days at once.
        var from = D(2021, 12, 13);
        DateOnly? cursor = D(2026, 12, 11);
        var asked = new List<DateOnly>();
        for (var today = D(2026, 12, 12); today <= D(2027, 1, 1); today = today.AddDays(1))
        {
            if (today >= D(2026, 12, 22) && today <= D(2026, 12, 24)) continue;
            foreach (var (windowFrom, windowTo) in DhanStockBackfillPlan.WindowsAfter(Days(from, today.AddDays(-1), Trading).ToList(), cursor))
            {
                Assert.True(windowTo.DayNumber - windowFrom.DayNumber <= 1);
                asked.AddRange(Days(windowFrom, windowTo, Trading));
                cursor = windowTo;
            }
        }

        // Every trading day once, in order: 14 to 18 Dec, 21 to 24, then 28 to 31.
        Assert.Equal(Days(D(2026, 12, 14), D(2026, 12, 31), Trading), asked);
        Assert.DoesNotContain(D(2026, 12, 25), asked);
    }

    [Fact]
    public void A_window_whose_units_keep_failing_stays_open_for_three_rounds_then_is_let_go()
    {
        // 12 Dec 2026: three units of 22 Jul 2022 failed twice with DH-904.
        var window = D(2022, 7, 22);
        var at = DhanTestKit.Ist(D(2026, 12, 12), 2, 28);
        var cursor = new DhanStockBackfillCursor { OptionsDoneThrough = D(2022, 7, 21), Codes = "1,2" };
        int rounds = DhanStockBackfillWorker.MaxHeldRounds;
        Assert.Equal(3, rounds);

        // The window stays open, the cursor short of it, and the hold survives a restart.
        Assert.True(cursor.HoldOpen(window, 3, rounds, at.AddMinutes(15)));
        var back = DhanStockBackfillCursor.Read(cursor.Write());
        Assert.Equal((window, 1, at.AddMinutes(15)), (back.HeldFrom!.Value, back.HeldRounds, back.HeldUntilUtc!.Value));
        Assert.Equal(D(2022, 7, 21), back.OptionsDoneThrough);

        // Round two: one still fails, so it stays open. Round three: still failing, so it
        // is let go, and one unit that always fails cannot stop the backfill.
        Assert.True(back.HoldOpen(window, 1, rounds, at.AddMinutes(32)));
        Assert.Equal(2, back.HeldRounds);
        Assert.False(back.HoldOpen(window, 1, rounds, at.AddMinutes(49)));
        Assert.Null(back.HeldFrom);
        Assert.Null(back.HeldUntilUtc);

        // A round with nothing failing ends a hold; a hold on another window starts at round one.
        Assert.True(back.HoldOpen(window, 2, rounds, at.AddMinutes(60)));
        Assert.False(back.HoldOpen(window, 0, rounds, at.AddMinutes(75)));
        Assert.Equal(0, back.HeldRounds);
        Assert.True(back.HoldOpen(D(2022, 7, 25), 1, rounds, at.AddMinutes(90)));
        Assert.Equal((D(2022, 7, 25), 1), (back.HeldFrom!.Value, back.HeldRounds));
    }

    // ---- when it runs --------------------------------------------------------

    private static DhanSessionDay Session(DateOnly day)
    {
        bool trading = Weekday(day);
        // NSE F&O from 7 Dec 2026: 09:15 to 15:45 IST.
        return new DhanSessionDay(trading, DhanTestKit.Ist(day, 9, 15), DhanTestKit.Ist(day, 15, 45));
    }

    private static DateTime? Quiet(DateTime utc) =>
        DhanStockBackfillClock.QuietUntil(utc, Session, new TimeSpan(8, 30, 0), new TimeSpan(16, 0, 0));

    [Fact]
    public void It_rests_on_a_trading_day_from_0830_until_1600_and_runs_at_night_and_at_weekends()
    {
        var tuesday = D(2026, 12, 8);

        Assert.Null(Quiet(DhanTestKit.Ist(tuesday, 2, 0)));
        Assert.Null(Quiet(DhanTestKit.Ist(tuesday, 8, 29)));
        Assert.Equal(DhanTestKit.Ist(tuesday, 16, 0), Quiet(DhanTestKit.Ist(tuesday, 8, 30)));
        Assert.Equal(DhanTestKit.Ist(tuesday, 16, 0), Quiet(DhanTestKit.Ist(tuesday, 11, 0)));
        Assert.Equal(DhanTestKit.Ist(tuesday, 16, 0), Quiet(DhanTestKit.Ist(tuesday, 15, 59)));
        Assert.Null(Quiet(DhanTestKit.Ist(tuesday, 16, 0)));
        Assert.Null(Quiet(DhanTestKit.Ist(tuesday, 23, 30)));
        Assert.Null(Quiet(DhanTestKit.Ist(D(2026, 12, 12), 11, 0)));   // Saturday
    }

    [Fact]
    public void A_late_close_or_an_evening_session_keeps_it_resting_until_fifteen_minutes_after()
    {
        var diwali = D(2026, 11, 8);   // a Sunday with a muhurat session, 18:00 to 19:00
        DhanSessionDay Muhurat(DateOnly d) => d == diwali
            ? new DhanSessionDay(true, DhanTestKit.Ist(d, 18, 0), DhanTestKit.Ist(d, 19, 0))
            : Session(d);

        var at = DhanTestKit.Ist(diwali, 18, 30);
        Assert.Equal(DhanTestKit.Ist(diwali, 19, 15), DhanStockBackfillClock.QuietUntil(at, Muhurat, new TimeSpan(8, 30, 0), new TimeSpan(16, 0, 0)));
        Assert.Null(DhanStockBackfillClock.QuietUntil(DhanTestKit.Ist(diwali, 19, 20), Muhurat, new TimeSpan(8, 30, 0), new TimeSpan(16, 0, 0)));
    }

    [Fact]
    public void Every_morning_it_rests_while_the_drive_archive_and_the_backup_read_the_days()
    {
        var from = new TimeSpan(5, 45, 0);
        var until = new TimeSpan(7, 30, 0);
        var saturday = D(2026, 12, 12);

        Assert.Null(DhanStockBackfillClock.ArchiveQuietUntil(DhanTestKit.Ist(saturday, 5, 44), from, until));
        Assert.Equal(DhanTestKit.Ist(saturday, 7, 30), DhanStockBackfillClock.ArchiveQuietUntil(DhanTestKit.Ist(saturday, 5, 45), from, until));
        Assert.Equal(DhanTestKit.Ist(saturday, 7, 30), DhanStockBackfillClock.ArchiveQuietUntil(DhanTestKit.Ist(saturday, 7, 29), from, until));
        Assert.Null(DhanStockBackfillClock.ArchiveQuietUntil(DhanTestKit.Ist(saturday, 7, 30), from, until));
        Assert.Null(DhanStockBackfillClock.ArchiveQuietUntil(DhanTestKit.Ist(saturday, 6, 0), until, from));   // an empty window is no pause
    }

    [Fact]
    public void It_stops_at_its_daily_share_and_before_the_process_reaches_85_percent_of_the_quota()
    {
        Assert.True(DhanStockBackfillClock.WithinBudget(59_999, 60_000, 70_000, 100_000));
        Assert.False(DhanStockBackfillClock.WithinBudget(60_000, 60_000, 60_000, 100_000));
        Assert.False(DhanStockBackfillClock.WithinBudget(10_000, 60_000, 85_000, 100_000));
    }

    [Fact]
    public void Candles_keep_the_cash_session_only()
    {
        var day = D(2022, 1, 3);

        Assert.False(DhanStockOptionHistory.InCandleSession(DhanTestKit.Ist(day, 9, 7)));
        Assert.True(DhanStockOptionHistory.InCandleSession(DhanTestKit.Ist(day, 9, 15)));
        Assert.True(DhanStockOptionHistory.InCandleSession(DhanTestKit.Ist(day, 15, 29)));
        Assert.False(DhanStockOptionHistory.InCandleSession(DhanTestKit.Ist(day, 15, 30)));
    }

    // ---- the rate gate -----------------------------------------------------

    [Fact]
    public async Task A_background_call_lets_a_desk_call_that_is_waiting_go_first()
    {
        var gate = new DhanRateGate(Enum.GetValues<DhanRateClass>().ToDictionary(c => c, _ => TimeSpan.Zero));
        var order = new List<string>();
        var release = new TaskCompletionSource();

        // The desk holds the slot; a background call and then another desk call queue behind it.
        var holding = gate.SendAsync(DhanRateClass.Data, async () => { await release.Task; lock (order) order.Add("desk-1"); return 1; }, default);
        var background = gate.SendAsync(DhanRateClass.Data, () => { lock (order) order.Add("backfill"); return Task.FromResult(2); }, default, background: true);
        await Task.Delay(20);
        var desk = gate.SendAsync(DhanRateClass.Data, () => { lock (order) order.Add("desk-2"); return Task.FromResult(3); }, default);
        await Task.Delay(20);

        release.SetResult();
        await Task.WhenAll(holding, background, desk);

        Assert.Equal(new[] { "desk-1", "desk-2", "backfill" }, order);
    }

    [Fact]
    public async Task A_background_call_goes_at_once_when_nobody_waits()
    {
        var gate = new DhanRateGate(Enum.GetValues<DhanRateClass>().ToDictionary(c => c, _ => TimeSpan.Zero));

        int answer = await gate.SendAsync(DhanRateClass.Data, () => Task.FromResult(7), default, background: true);

        Assert.Equal(7, answer);
        Assert.Equal(1, gate.Today().Data);
    }
}
