using AlgoTrading.Api.Services;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The 200-level depth recorder's API side: which contract it records and when,
/// how often it may start, what it stores, and how a book is rebuilt.
/// </summary>
/// <remarks>
/// December 2026: Friday 4 Dec closes at 15:30, Monday 7 Dec is the first day of
/// the 15:45 derivatives close, Tuesday 29 Dec is the NIFTY December future's
/// expiry, and Christmas, Friday 25 Dec, stands in for an exchange holiday. The
/// contracts are the real ones from Dhan's instrument master (NIFTY Dec 2026
/// future: 58875).
/// </remarks>
public class DhanDepth200Tests
{
    private static readonly DateOnly Friday = new(2026, 12, 4);
    private static readonly DateOnly FirstLateClose = new(2026, 12, 7);
    private static readonly DateOnly DecemberExpiry = new(2026, 12, 29);
    private static readonly DateOnly Christmas = new(2026, 12, 25);

    private static readonly DhanDepth200Contract December = new("NSE:NIFTY26DECFUT", "NSE_FNO", 58875, DecemberExpiry);
    private static readonly DhanDepth200Contract January = new("NSE:NIFTY27JANFUT", "NSE_FNO", 54749, new DateOnly(2027, 1, 25));
    private static readonly DhanDepth200Contract February = new("NSE:NIFTY27FEBFUT", "NSE_FNO", 67118, new DateOnly(2027, 2, 23));
    private static readonly DhanDepth200Contract[] Futures = [February, December, January];

    private static DateTime Ist(DateOnly day, int h, int mi, int s = 0)
        => new DateTime(day.Year, day.Month, day.Day, h, mi, s, DateTimeKind.Utc).AddMinutes(-330);

    private static readonly MarketSessionService Sessions = new(new MarketIntelligenceTestKit.Calendar(Christmas));

    private static DhanDepth200Plan? Plan(DateOnly day, IReadOnlyList<DhanDepth200Contract>? futures = null)
    {
        var fo = Sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
        var cm = Sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "CM");
        return DhanDepth200Schedule.PlanOn(day, fo.IsTradingDay, fo.SessionOpenUtc, fo.SessionCloseUtc, cm.SessionCloseUtc, futures ?? Futures);
    }

    // ---------- the day's plan ----------

    [Fact]
    public void An_ordinary_day_records_the_near_month_from_before_the_open_to_after_the_close()
    {
        var leg = Assert.Single(Plan(Friday)!.Legs);
        Assert.Equal(December, leg.Contract);
        Assert.Equal(Ist(Friday, 9, 13), leg.FromUtc);
        Assert.Equal(Ist(Friday, 15, 32), leg.UntilUtc);
    }

    [Fact]
    public void From_7_Dec_the_window_follows_the_later_derivatives_close()
    {
        var leg = Assert.Single(Plan(FirstLateClose)!.Legs);
        Assert.Equal(Ist(FirstLateClose, 9, 13), leg.FromUtc);
        Assert.Equal(Ist(FirstLateClose, 15, 47), leg.UntilUtc);
    }

    [Fact]
    public void A_holiday_or_a_weekend_has_no_plan()
    {
        Assert.Null(Plan(Christmas));
        Assert.Null(Plan(new DateOnly(2026, 12, 12)));
        Assert.Null(Plan(new DateOnly(2026, 12, 13)));
    }

    [Fact]
    public void On_expiry_day_the_expiring_future_is_recorded_to_its_close_and_the_next_month_after_it()
    {
        var plan = Plan(DecemberExpiry)!;

        Assert.Equal(2, plan.Legs.Count);
        Assert.Equal((December, Ist(DecemberExpiry, 9, 13), Ist(DecemberExpiry, 15, 31)),
            (plan.Legs[0].Contract, plan.Legs[0].FromUtc, plan.Legs[0].UntilUtc));
        Assert.Equal((January, Ist(DecemberExpiry, 15, 31), Ist(DecemberExpiry, 15, 47)),
            (plan.Legs[1].Contract, plan.Legs[1].FromUtc, plan.Legs[1].UntilUtc));
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void Before_7_Dec_an_expiry_day_has_one_leg_because_everything_closes_at_1530()
    {
        var november = new DhanDepth200Contract("NSE:NIFTY26NOVFUT", "NSE_FNO", 11111, new DateOnly(2026, 11, 24));
        var leg = Assert.Single(Plan(new DateOnly(2026, 11, 24), [november, December])!.Legs);
        Assert.Equal(november, leg.Contract);
        Assert.Equal(Ist(new DateOnly(2026, 11, 24), 15, 32), leg.UntilUtc);
    }

    [Fact]
    public void The_day_after_expiry_the_next_month_is_the_near_month()
    {
        var leg = Assert.Single(Plan(new DateOnly(2026, 12, 30))!.Legs);
        Assert.Equal(January, leg.Contract);
    }

    [Fact]
    public void An_expiry_day_without_a_next_contract_stops_at_the_expiring_close_and_says_so()
    {
        var plan = Plan(DecemberExpiry, [December])!;
        var leg = Assert.Single(plan.Legs);
        Assert.Equal(Ist(DecemberExpiry, 15, 31), leg.UntilUtc);
        Assert.Contains(plan.Warnings, w => w.Contains("NSE:NIFTY26DECFUT expires today", StringComparison.Ordinal));
    }

    [Fact]
    public void No_contract_with_a_Dhan_id_is_a_plan_with_no_leg_and_the_reason()
    {
        var plan = Plan(Friday, [])!;
        Assert.Empty(plan.Legs);
        Assert.Contains(plan.Warnings, w => w.Contains("instrument import", StringComparison.Ordinal));
    }

    [Fact]
    public void A_special_session_moves_the_window_with_its_hours()
    {
        var plan = DhanDepth200Schedule.PlanOn(Friday, true, Ist(Friday, 18, 0), Ist(Friday, 19, 0), Ist(Friday, 19, 0), Futures)!;
        var leg = Assert.Single(plan.Legs);
        Assert.Equal((Ist(Friday, 17, 58), Ist(Friday, 19, 2)), (leg.FromUtc, leg.UntilUtc));
    }

    [Fact]
    public void The_leg_on_at_a_moment_is_the_one_whose_window_holds_it()
    {
        var plan = Plan(DecemberExpiry);
        Assert.Null(DhanDepth200Schedule.LegAt(Ist(DecemberExpiry, 9, 12), plan));
        Assert.Equal(December, DhanDepth200Schedule.LegAt(Ist(DecemberExpiry, 15, 30, 59), plan)!.Contract);
        Assert.Equal(January, DhanDepth200Schedule.LegAt(Ist(DecemberExpiry, 15, 31), plan)!.Contract);
        Assert.Null(DhanDepth200Schedule.LegAt(Ist(DecemberExpiry, 15, 47), plan));
        Assert.Null(DhanDepth200Schedule.LegAt(Ist(Friday, 10, 0), null));
    }

    // ---------- when to start ----------

    private static bool Due(DateTime now, DhanDepth200LegRecord? record = null, bool stopped = false)
    {
        var day = IstTime.DateOf(now);
        return DhanDepth200Schedule.Due(now, DhanDepth200Schedule.LegAt(now, Plan(day)), record ?? DhanDepth200LegRecord.None, stopped);
    }

    [Theory]
    [InlineData(9, 12, 59, false)]
    [InlineData(9, 13, 0, true)]
    [InlineData(12, 0, 0, true)]
    [InlineData(15, 44, 59, true)]
    [InlineData(15, 45, 0, false)]   // two minutes from the end: not worth a socket
    [InlineData(16, 0, 0, false)]
    public void It_starts_inside_the_window_only(int h, int mi, int s, bool due)
    {
        Assert.Equal(due, Due(Ist(FirstLateClose, h, mi, s)));
    }

    [Fact]
    public void One_process_at_a_time_none_once_done_and_none_after_a_refusal()
    {
        var now = Ist(Friday, 11, 0);
        Assert.False(Due(now, new DhanDepth200LegRecord(1, now.AddHours(-1), Running: true, Done: false)));
        Assert.False(Due(now, new DhanDepth200LegRecord(1, now.AddHours(-1), Running: false, Done: true)));
        Assert.False(Due(now, stopped: true));
    }

    [Theory]
    [InlineData(1, 59, false)]
    [InlineData(1, 60, true)]
    [InlineData(2, 119, false)]
    [InlineData(2, 120, true)]
    [InlineData(3, 240, true)]
    [InlineData(5, 959, false)]
    [InlineData(5, 960, true)]
    public void A_failed_leg_waits_longer_before_each_start(int starts, int secondsSinceLast, bool due)
    {
        var now = Ist(Friday, 11, 0);
        Assert.Equal(due, Due(now, new DhanDepth200LegRecord(starts, now.AddSeconds(-secondsSinceLast), false, false)));
    }

    [Fact]
    public void A_leg_starts_at_most_six_times_and_pauses_up_to_sixteen_minutes()
    {
        var now = Ist(Friday, 11, 0);
        Assert.False(Due(now, new DhanDepth200LegRecord(DhanDepth200Schedule.MaxStartsPerLeg, now.AddHours(-1), false, false)));
        Assert.Equal(
            [0, 1, 2, 4, 8, 16, 16],
            Enumerable.Range(0, 7).Select(n => (int)DhanDepth200Schedule.RetryAfter(n).TotalMinutes));
    }

    [Theory]
    [InlineData(0, DhanDepth200Exit.Recorded)]
    [InlineData(3, DhanDepth200Exit.NothingStreamed)]
    [InlineData(4, DhanDepth200Exit.Refused)]
    [InlineData(5, DhanDepth200Exit.Busy)]
    [InlineData(1, DhanDepth200Exit.Failed)]
    [InlineData(null, DhanDepth200Exit.Failed)]
    public void The_exit_codes_are_the_python_recorders(int? code, DhanDepth200Exit exit)
    {
        Assert.Equal(exit, DhanDepth200Schedule.ReadExit(code));
    }

    [Fact]
    public void A_leg_that_ran_to_its_end_is_done_a_refusal_stops_the_day_and_a_new_day_starts_clean()
    {
        var state = new DhanDepth200State();
        state.Started(Friday, 58875, Ist(Friday, 9, 13));
        Assert.True(state.Leg(Friday, 58875).Running);
        state.Ended(Friday, 58875, Ist(Friday, 10, 0), DhanDepth200Exit.Failed, "crashed");
        Assert.Equal(new DhanDepth200LegRecord(1, Ist(Friday, 9, 13), false, false), state.Leg(Friday, 58875));

        state.Started(Friday, 58875, Ist(Friday, 10, 1));
        state.Ended(Friday, 58875, Ist(Friday, 15, 32), DhanDepth200Exit.Recorded, "recorded.");
        Assert.True(state.Leg(Friday, 58875).Done);
        Assert.Null(state.StoppedBecause(Friday));

        state.Started(Friday, 54749, Ist(Friday, 15, 31));
        state.Ended(Friday, 54749, Ist(Friday, 15, 31), DhanDepth200Exit.Refused, "805");
        Assert.Equal("805", state.StoppedBecause(Friday));
        Assert.Equal("805", state.LastOutcome);

        var monday = FirstLateClose;
        Assert.Null(state.StoppedBecause(monday));
        Assert.Equal(DhanDepth200LegRecord.None, state.Leg(monday, 58875));
    }

    [Fact]
    public void A_message_is_said_once_a_day()
    {
        var state = new DhanDepth200State();
        Assert.True(state.FirstTime(Friday, "refused"));
        Assert.False(state.FirstTime(Friday, "refused"));
        Assert.True(state.FirstTime(FirstLateClose, "refused"));
    }

    [Fact]
    public void The_command_line_is_the_one_the_python_recorder_reads()
    {
        var leg = Plan(FirstLateClose)!.Legs[0];
        var settings = new DhanDepth200Settings { SnapshotEverySeconds = 60, MinIntervalMs = 0 };
        Assert.Equal(
            ["-m", "market_data.live.dhan_depth", "--session", "2026-12-07", "--segment", "NSE_FNO", "--security-id", "58875",
             "--symbol", "NSE:NIFTY26DECFUT", "--until", "2026-12-07T10:17:00Z", "--snapshot-every", "60", "--min-interval-ms", "0"],
            DhanDepth200Command.Arguments(FirstLateClose, leg, settings));
        Assert.Equal("market_data", ForecastJobRunner.PackageOf(DhanDepth200Command.Arguments(FirstLateClose, leg, settings)));
    }

    [Fact]
    public void The_switch_is_off_until_turned_on()
    {
        var settings = new DhanSettings();
        Assert.False(settings.Depth200.Enabled);
        Assert.Equal("NIFTY", settings.Depth200.Underlying);
    }

    [Fact]
    public void The_outcome_line_names_why_a_leg_ended()
    {
        Assert.Equal("another depth recorder was still running.",
            DhanDepth200Scheduler.Describe(DhanDepth200Exit.Busy, new ForecastRunResult("exited with code 5", null)));
        Assert.Equal("the recorder exited with code 1. Last line: [dhan-depth200] done",
            DhanDepth200Scheduler.Describe(DhanDepth200Exit.Failed, new ForecastRunResult("exited with code 1", "[dhan-depth200] done")));
    }

    // ---------- which contract ----------

    private static TradingDbContext Db() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"dhan-depth-{Guid.NewGuid():N}").Options);

    private static void Future(TradingDbContext db, string underlying, DateOnly expiry, string? dhan, string exchange = "NSE")
    {
        var symbol = $"{exchange}:{underlying}{expiry:yyMMM}FUT".ToUpperInvariant();
        db.Instruments.Add(new Instrument { Symbol = symbol, Exchange = exchange, InstrumentType = "FUT", Underlying = underlying, ExpiryDate = expiry });
        if (dhan is not null)
            db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = DhanProvider.Key, CanonicalSymbol = symbol, VendorSymbol = dhan });
    }

    [Fact]
    public async Task The_contracts_are_the_underlyings_live_NSE_futures_with_Dhan_ids_nearest_first()
    {
        await using var db = Db();
        Future(db, "NIFTY", new DateOnly(2027, 2, 23), "NSE_FNO:67118:FUTIDX");
        Future(db, "NIFTY", DecemberExpiry, "NSE_FNO:58875:FUTIDX");
        Future(db, "NIFTY", new DateOnly(2027, 1, 25), "NSE_FNO:54749:FUTIDX");
        Future(db, "NIFTY", new DateOnly(2027, 3, 30), "NSE_FNO:70000:FUTIDX");   // a fourth: not needed
        Future(db, "NIFTY", new DateOnly(2026, 11, 24), "NSE_FNO:11111:FUTIDX");  // expired
        Future(db, "NIFTY", new DateOnly(2027, 6, 29), null);                     // no Dhan id
        Future(db, "BANKNIFTY", DecemberExpiry, "NSE_FNO:22222:FUTIDX");          // another underlying
        await db.SaveChangesAsync();

        var futures = await new DhanDepth200Contracts(db).FuturesAsync("nifty", Friday);

        Assert.Equal([December, January, February], futures);
    }

    [Fact]
    public async Task A_contract_whose_Dhan_id_is_not_on_NSE_FnO_is_left_out()
    {
        await using var db = Db();
        Future(db, "NIFTY", DecemberExpiry, "NSE_EQ:58875:EQUITY");
        await db.SaveChangesAsync();
        Assert.Empty(await new DhanDepth200Contracts(db).FuturesAsync("NIFTY", Friday));
    }

    [Fact]
    public async Task The_plan_for_a_day_reads_the_sessions_and_the_contracts()
    {
        await using var db = Db();
        Future(db, "NIFTY", DecemberExpiry, "NSE_FNO:58875:FUTIDX");
        Future(db, "NIFTY", new DateOnly(2027, 1, 25), "NSE_FNO:54749:FUTIDX");
        await db.SaveChangesAsync();
        var contracts = new DhanDepth200Contracts(db);

        var expiry = await DhanDepth200Scheduler.PlanForAsync(Sessions, contracts, "NIFTY", DecemberExpiry, CancellationToken.None);
        Assert.Equal(["NSE:NIFTY26DECFUT", "NSE:NIFTY27JANFUT"], expiry!.Legs.Select(l => l.Contract.Symbol));
        Assert.Null(await DhanDepth200Scheduler.PlanForAsync(Sessions, contracts, "NIFTY", Christmas, CancellationToken.None));
    }

    // ---------- what it stores ----------

    private static readonly DateTime T0 = Ist(FirstLateClose, 9, 15);

    private static DhanDepth200RowIn Snapshot(string side, long seq, DateTime at, params (int Price, int Qty, int Orders)[] levels)
    {
        var book = levels.ToDictionary(l => l.Price, l => (l.Qty, l.Orders));
        return Row(DhanDepth200Kinds.Snapshot, side, seq, at, levels, book);
    }

    private static DhanDepth200RowIn Change(string side, long seq, DateTime at, Dictionary<int, (int Qty, int Orders)> book, params (int Price, int Qty, int Orders)[] changes)
    {
        foreach (var (price, qty, orders) in changes)
        {
            if (qty == 0) book.Remove(price);
            else book[price] = (qty, orders);
        }
        return Row(DhanDepth200Kinds.Change, side, seq, at, changes, book);
    }

    private static DhanDepth200RowIn Row(string kind, string side, long seq, DateTime at, (int Price, int Qty, int Orders)[] levels, Dictionary<int, (int Qty, int Orders)> book)
    {
        int? best = book.Count == 0 ? null : side == "bid" ? book.Keys.Max() : book.Keys.Min();
        int? edge = book.Count == 0 ? null : side == "bid" ? book.Keys.Min() : book.Keys.Max();
        return new DhanDepth200RowIn(at, kind, seq, 1, side,
            levels.Select(l => l.Price).ToArray(), levels.Select(l => l.Qty).ToArray(), levels.Select(l => l.Orders).ToArray(),
            best, best is { } b ? book[b].Qty : null, edge, book.Count, book.Values.Sum(v => (long)v.Qty), book.Values.Sum(v => (long)v.Orders));
    }

    private static DhanDepth200Batch Batch(params DhanDepth200RowIn[] rows) => new(FirstLateClose, "NSE:NIFTY26DECFUT", "NSE_FNO", 58875, rows);

    [Fact]
    public void A_batch_as_the_python_recorder_posts_it_binds_and_validates()
    {
        // Printed by market_data/live/dhan_depth.py (SideBook.take, the envelope main() posts).
        const string posted = """
            {"session": "2026-12-07", "symbol": "NSE:NIFTY26DECFUT", "segment": "NSE_FNO", "securityId": 58875, "rows": [
             {"receivedUtc": "2026-12-07T03:45:00.250000Z", "kind": "snapshot", "side": "bid", "seq": 1, "connection": 1,
              "prices": [2601230, 2601220], "quantities": [650, 1300], "orders": [3, 5], "bestPrice": 2601230, "bestQuantity": 650,
              "edgePrice": 2601220, "levels": 2, "totalQuantity": 1950, "totalOrders": 8, "raw": "jAw=", "note": "first packet of connection 1"},
             {"receivedUtc": "2026-12-07T03:45:00.430500Z", "kind": "change", "side": "bid", "seq": 2, "connection": 1,
              "prices": [2601240, 2601220], "quantities": [130, 0], "orders": [1, 0], "bestPrice": 2601240, "bestQuantity": 130,
              "edgePrice": 2601230, "levels": 2, "totalQuantity": 780, "totalOrders": 4}]}
            """;
        var batch = System.Text.Json.JsonSerializer.Deserialize<DhanDepth200Batch>(posted, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        var rows = DhanDepth200Store.ToRows(batch);

        Assert.Equal((FirstLateClose, 58875L, "NSE_FNO"), (batch.Session, batch.SecurityId, batch.Segment));
        Assert.Equal(new DateTime(2026, 12, 7, 3, 45, 0, 430, DateTimeKind.Utc).AddTicks(5000), rows[1].ReceivedUtc);
        Assert.Equal(DateTimeKind.Utc, rows[1].ReceivedUtc.Kind);
        Assert.Equal([0x8c, 0x0c], rows[0].Raw);
        Assert.Equal([2601240, 2601220], rows[1].PricesPaise);
        Assert.Equal([130, 0], rows[1].Quantities);
        Assert.Equal(2601230, rows[1].EdgePricePaise);
        Assert.True(DhanDepth200Book.Rebuild(rows[0], [rows[1]]).Verified);
    }

    [Fact]
    public async Task Rows_are_stored_and_a_batch_posted_twice_stores_nothing_new()
    {
        await using var db = Db();
        var store = new DhanDepth200Store(db);
        var batch = Batch(
            Snapshot("bid", 1, T0, (2601230, 650, 3), (2601220, 1300, 5)),
            Snapshot("ask", 1, T0, (2601240, 325, 2)));

        Assert.Equal(2, await store.StoreAsync(batch));
        Assert.Equal(0, await store.StoreAsync(batch));

        var bid = await db.DhanDepth200Updates.AsNoTracking().SingleAsync(u => u.Side == "bid");
        Assert.Equal((FirstLateClose, 58875L, "NSE_FNO", "NSE:NIFTY26DECFUT", "snapshot", 1L, (short)1),
            (bid.SessionDate, bid.SecurityId, bid.ExchangeSegment, bid.Symbol, bid.Kind, bid.Seq, bid.Connection));
        Assert.Equal([2601230, 2601220], bid.PricesPaise);
        Assert.Equal([650, 1300], bid.Quantities);
        Assert.Equal((2601230, 650, 2601220, (short)2, 1950L, 8L), (bid.BestPricePaise, bid.BestQuantity, bid.EdgePricePaise, bid.Levels, bid.TotalQuantity, bid.TotalOrders));
        Assert.Equal(DateTimeKind.Utc, bid.ReceivedUtc.Kind);

        var counts = await store.CountsAsync(FirstLateClose);
        Assert.Equal(1, counts.Rows["snapshot bid"]);
        Assert.Equal(1, counts.Rows["snapshot ask"]);
        Assert.Equal((T0, T0, "NSE:NIFTY26DECFUT"), (counts.FirstUtc, counts.LastUtc, counts.Symbol));
        Assert.Equal(58875, await store.LatestSecurityIdAsync());
        Assert.Empty(await store.ChunkSizesAsync());     // not TimescaleDB here
    }

    public static TheoryData<string, DhanDepth200RowIn> BadRows => new()
    {
        { "kind", new DhanDepth200RowIn(T0, "quote", 1, 1, "bid") },
        { "side", new DhanDepth200RowIn(T0, "change", 1, 1, null) },
        { "side on a disconnect", new DhanDepth200RowIn(T0, "disconnect", 1, 1, "bid", Raw: "AA==") },
        { "seq", new DhanDepth200RowIn(T0, "change", 0, 1, "bid") },
        { "lengths", new DhanDepth200RowIn(T0, "change", 1, 1, "bid", [1, 2], [1], [1, 1]) },
        { "zero price", new DhanDepth200RowIn(T0, "change", 1, 1, "bid", [0], [1], [1]) },
        { "negative quantity", new DhanDepth200RowIn(T0, "change", 1, 1, "bid", [1], [-1], [1]) },
        { "an empty level in a snapshot", new DhanDepth200RowIn(T0, "snapshot", 1, 1, "bid", [1], [0], [0]) },
        { "a price twice", new DhanDepth200RowIn(T0, "change", 1, 1, "bid", [5, 5], [1, 2], [1, 1]) },
        { "a snapshot over 200 levels", new DhanDepth200RowIn(T0, "snapshot", 1, 1, "ask", Enumerable.Range(1, 201).ToArray(), Enumerable.Repeat(1, 201).ToArray(), Enumerable.Repeat(1, 201).ToArray()) },
        { "raw not base64", new DhanDepth200RowIn(T0, "unknown", 1, 1, Raw: "not base64!") },
        { "an unknown packet without its bytes", new DhanDepth200RowIn(T0, "unknown", 1, 1) },
        { "summary", new DhanDepth200RowIn(T0, "change", 1, 1, "bid", Levels: 201) },
    };

    [Theory]
    [MemberData(nameof(BadRows))]
    public async Task A_batch_with_one_bad_row_is_refused_whole(string why, DhanDepth200RowIn bad)
    {
        await using var db = Db();
        var good = Snapshot("bid", 1, T0, (2601230, 650, 3));
        var ex = await Assert.ThrowsAsync<DhanDepth200BatchException>(() => new DhanDepth200Store(db).StoreAsync(Batch(good, bad with { ReceivedUtc = T0.AddSeconds(1) })));
        Assert.StartsWith("Row 1:", ex.Message);
        Assert.Equal(0, await db.DhanDepth200Updates.CountAsync());
        Assert.NotNull(why);
    }

    [Fact]
    public void A_batch_must_name_an_NSE_instrument()
    {
        var row = Snapshot("bid", 1, T0, (2601230, 650, 3));
        Assert.Throws<DhanDepth200BatchException>(() => DhanDepth200Store.ToRows(new DhanDepth200Batch(FirstLateClose, "NSE:NIFTY26DECFUT", "BSE_FNO", 58875, [row])));
        Assert.Throws<DhanDepth200BatchException>(() => DhanDepth200Store.ToRows(new DhanDepth200Batch(FirstLateClose, "NSE:NIFTY26DECFUT", "NSE_FNO", 0, [row])));
        Assert.Throws<DhanDepth200BatchException>(() => DhanDepth200Store.ToRows(new DhanDepth200Batch(FirstLateClose, " ", "NSE_FNO", 58875, [row])));
        Assert.Throws<DhanDepth200BatchException>(() => DhanDepth200Store.ToRows(Batch(Enumerable.Range(1, DhanDepth200Store.MaxBatch + 1)
            .Select(i => Snapshot("bid", i, T0.AddMilliseconds(i), (2601230, 650, 3))).ToArray())));
    }

    [Fact]
    public void An_unknown_packet_keeps_its_bytes_and_has_no_side()
    {
        var bytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var row = Assert.Single(DhanDepth200Store.ToRows(Batch(new DhanDepth200RowIn(T0, "unknown", 1, 1, Raw: Convert.ToBase64String(bytes), Code: 77, Note: "?"))));
        Assert.Equal((string.Empty, (short?)77), (row.Side, row.ResponseCode));
        Assert.Equal(bytes, row.Raw);
        Assert.Empty(row.PricesPaise);
    }

    // ---------- rebuilding a book ----------

    private static DhanDepth200Update Stored(DhanDepth200RowIn row) => DhanDepth200Store.ToRows(Batch(row)).Single();

    [Fact]
    public void A_book_is_its_snapshot_with_the_changes_after_it_applied_best_first()
    {
        var book = new Dictionary<int, (int, int)>();
        var snapshot = Stored(Snapshot("bid", 1, T0, (2601230, 650, 3), (2601220, 1300, 5), (2601210, 65, 1)));
        foreach (var (price, qty, orders) in new[] { (2601230, 650, 3), (2601220, 1300, 5), (2601210, 65, 1) }) book[price] = (qty, orders);
        var first = Stored(Change("bid", 2, T0.AddMilliseconds(200), book, (2601240, 130, 1), (2601210, 0, 0)));   // a better bid in, the edge out
        var second = Stored(Change("bid", 3, T0.AddMilliseconds(400), book, (2601230, 325, 2)));                   // the old best partly taken

        var rebuilt = DhanDepth200Book.Rebuild(snapshot, [first, second]);

        Assert.True(rebuilt.Verified, rebuilt.Problem);
        Assert.Equal([(2601240, 130, 1), (2601230, 325, 2), (2601220, 1300, 5)], rebuilt.BestFirst());
        Assert.Equal((T0, T0.AddMilliseconds(400), 3L, 2), (rebuilt.SnapshotUtc, rebuilt.ThroughUtc, rebuilt.LastSeq, rebuilt.ChangesApplied));
    }

    [Fact]
    public void An_ask_book_is_best_first_from_the_lowest_price()
    {
        var snapshot = Stored(Snapshot("ask", 1, T0, (2601250, 65, 1), (2601240, 325, 2)));
        Assert.Equal([(2601240, 325, 2), (2601250, 65, 1)], DhanDepth200Book.Rebuild(snapshot, []).BestFirst());
    }

    [Fact]
    public void A_missing_row_is_said_not_hidden()
    {
        var book = new Dictionary<int, (int, int)> { [2601230] = (650, 3) };
        var snapshot = Stored(Snapshot("bid", 1, T0, (2601230, 650, 3)));
        var change = Stored(Change("bid", 3, T0.AddSeconds(1), book, (2601230, 700, 4)));   // seq 2 never arrived

        var rebuilt = DhanDepth200Book.Rebuild(snapshot, [change]);

        Assert.False(rebuilt.Verified);
        Assert.Contains("seq 3 follows seq 1", rebuilt.Problem);
    }

    [Fact]
    public void A_step_that_disagrees_with_its_rows_summary_is_said()
    {
        var snapshot = Stored(Snapshot("bid", 1, T0, (2601230, 650, 3)));
        var lying = Stored(new DhanDepth200RowIn(T0.AddSeconds(1), "change", 2, 1, "bid", [2601230], [700], [4], 2601230, 700, 2601230, 1, 999, 4));

        var rebuilt = DhanDepth200Book.Rebuild(snapshot, [lying]);

        Assert.False(rebuilt.Verified);
        Assert.Contains("700 quantity", rebuilt.Problem);
        Assert.Contains("the row says 1, 999", rebuilt.Problem);
    }

    [Fact]
    public async Task A_range_is_the_book_at_its_start_and_every_row_inside_it()
    {
        await using var db = Db();
        var store = new DhanDepth200Store(db);
        var bids = new Dictionary<int, (int, int)> { [2601230] = (650, 3) };
        var asks = new Dictionary<int, (int, int)> { [2601240] = (325, 2) };
        await store.StoreAsync(Batch(
            Snapshot("bid", 1, T0, (2601230, 650, 3)),
            Snapshot("ask", 1, T0, (2601240, 325, 2)),
            Change("bid", 2, T0.AddSeconds(10), bids, (2601230, 1300, 5)),
            Change("ask", 2, T0.AddSeconds(20), asks, (2601240, 0, 0), (2601250, 65, 1)),
            Change("bid", 3, T0.AddSeconds(40), bids, (2601240, 130, 1)),
            Change("bid", 4, T0.AddSeconds(50), bids, (2601240, 0, 0))));

        var range = await store.ReadAsync(58875, T0.AddSeconds(30), T0.AddSeconds(60), maxRows: 10);

        Assert.True(range.Bid!.Verified, range.Bid.Problem);
        Assert.Equal([(2601230, 1300, 5)], range.Bid.BestFirst());
        Assert.Equal([(2601250, 65, 1)], range.Ask!.BestFirst());
        Assert.Equal([3L, 4L], range.Updates.Select(u => u.Seq));
        Assert.False(range.Truncated);
        Assert.Equal("NSE:NIFTY26DECFUT", range.Symbol);

        var capped = await store.ReadAsync(58875, T0.AddSeconds(30), T0.AddSeconds(60), maxRows: 1);
        Assert.True(capped.Truncated);
        Assert.Single(capped.Updates);

        var before = await store.ReadAsync(58875, T0.AddSeconds(-5), T0.AddSeconds(-1), maxRows: 10);
        Assert.Null(before.Bid);
    }
}
