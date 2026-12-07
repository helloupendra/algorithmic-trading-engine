using System.Text.Json;
using AlgoTrading.Api.Services;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The trades recorder's API side: its day on the depth recorder's contract and
/// legs with the earlier start, its own starts and stop, its command line and
/// switch, what it stores and refuses, and the day's figures it reports.
/// </summary>
/// <remarks>
/// December 2026 as in <see cref="DhanDepth200Tests"/>: Friday 4 Dec closes at
/// 15:30, Monday 7 Dec is the first day of the 15:45 derivatives close, Tuesday
/// 29 Dec is the NIFTY December future's expiry, and Christmas stands in for an
/// exchange holiday. The rows are the ones <c>market_data/live/dhan_trades.py</c>
/// posts for packets built from Dhan's layout.
/// </remarks>
public class DhanTradesTests
{
    private static readonly DateOnly Friday = new(2026, 12, 4);
    private static readonly DateOnly FirstLateClose = new(2026, 12, 7);
    private static readonly DateOnly DecemberExpiry = new(2026, 12, 29);
    private static readonly DateOnly Christmas = new(2026, 12, 25);

    private static readonly DhanDepth200Contract December = new("NSE:NIFTY26DECFUT", "NSE_FNO", 58875, DecemberExpiry);
    private static readonly DhanDepth200Contract January = new("NSE:NIFTY27JANFUT", "NSE_FNO", 54749, new DateOnly(2027, 1, 25));
    private static readonly DhanDepth200Contract[] Futures = [January, December];

    private static DateTime Ist(DateOnly day, int h, int mi, int s = 0)
        => new DateTime(day.Year, day.Month, day.Day, h, mi, s, DateTimeKind.Utc).AddMinutes(-330);

    private static readonly MarketSessionService Sessions = new(new MarketIntelligenceTestKit.Calendar(Christmas));

    private static DhanDepth200Plan? Plan(DateOnly day, IReadOnlyList<DhanDepth200Contract>? futures = null)
    {
        var fo = Sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
        var cm = Sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "CM");
        return DhanTradesSchedule.PlanOn(day, fo.IsTradingDay, fo.SessionOpenUtc, fo.SessionCloseUtc, cm.SessionCloseUtc, futures ?? Futures);
    }

    // ---------- the day's plan ----------

    [Fact]
    public void An_ordinary_day_records_the_near_month_from_fifteen_minutes_before_the_open()
    {
        var leg = Assert.Single(Plan(Friday)!.Legs);
        Assert.Equal(December, leg.Contract);
        Assert.Equal((Ist(Friday, 9, 0), Ist(Friday, 15, 32)), (leg.FromUtc, leg.UntilUtc));
    }

    [Fact]
    public void From_7_Dec_the_window_follows_the_later_derivatives_close()
    {
        var leg = Assert.Single(Plan(FirstLateClose)!.Legs);
        Assert.Equal((Ist(FirstLateClose, 9, 0), Ist(FirstLateClose, 15, 47)), (leg.FromUtc, leg.UntilUtc));
    }

    [Fact]
    public void A_holiday_or_a_weekend_has_no_plan()
    {
        Assert.Null(Plan(Christmas));
        Assert.Null(Plan(new DateOnly(2026, 12, 12)));
    }

    [Fact]
    public void On_expiry_day_it_rolls_where_the_depth_recorder_rolls()
    {
        var plan = Plan(DecemberExpiry)!;

        Assert.Equal(
            [(December, Ist(DecemberExpiry, 9, 0), Ist(DecemberExpiry, 15, 31)), (January, Ist(DecemberExpiry, 15, 31), Ist(DecemberExpiry, 15, 47))],
            plan.Legs.Select(l => (l.Contract, l.FromUtc, l.UntilUtc)));
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void The_two_recorders_share_contract_and_legs_and_only_the_first_start_differs()
    {
        foreach (var day in new[] { Friday, FirstLateClose, DecemberExpiry, new DateOnly(2026, 12, 30) })
        {
            var fo = Sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
            var cm = Sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "CM");
            var depth = DhanDepth200Schedule.PlanOn(day, true, fo.SessionOpenUtc, fo.SessionCloseUtc, cm.SessionCloseUtc, Futures)!;
            var trades = Plan(day)!;

            Assert.Equal(depth.Legs.Select(l => (l.Contract, l.UntilUtc)), trades.Legs.Select(l => (l.Contract, l.UntilUtc)));
            Assert.Equal(depth.Legs.Skip(1), trades.Legs.Skip(1));
            Assert.Equal(TimeSpan.FromMinutes(13), depth.Legs[0].FromUtc - trades.Legs[0].FromUtc);
            Assert.Equal(Ist(day, 9, 13), depth.Legs[0].FromUtc);         // the depth recorder's own start is unchanged
        }
    }

    [Fact]
    public void An_expiry_day_without_a_next_contract_and_a_day_without_any_say_so()
    {
        var plan = Plan(DecemberExpiry, [December])!;
        Assert.Equal(Ist(DecemberExpiry, 9, 0), Assert.Single(plan.Legs).FromUtc);
        Assert.Contains(plan.Warnings, w => w.Contains("expires today", StringComparison.Ordinal));

        var none = Plan(Friday, [])!;
        Assert.Empty(none.Legs);
        Assert.Contains(none.Warnings, w => w.Contains("instrument import", StringComparison.Ordinal));
    }

    [Fact]
    public void A_special_session_moves_the_window_with_its_hours()
    {
        var plan = DhanTradesSchedule.PlanOn(Friday, true, Ist(Friday, 18, 0), Ist(Friday, 19, 0), Ist(Friday, 19, 0), Futures)!;
        var leg = Assert.Single(plan.Legs);
        Assert.Equal((Ist(Friday, 17, 45), Ist(Friday, 19, 2)), (leg.FromUtc, leg.UntilUtc));
    }

    // ---------- when to start ----------

    private static bool Due(DateTime now, DhanDepth200LegRecord? record = null)
    {
        var day = IstTime.DateOf(now);
        return DhanTradesSchedule.Due(now, DhanTradesSchedule.LegAt(now, Plan(day)), record ?? DhanDepth200LegRecord.None, stoppedToday: false);
    }

    [Theory]
    [InlineData(8, 59, 59, false)]
    [InlineData(9, 0, 0, true)]
    [InlineData(9, 14, 0, true)]
    [InlineData(15, 44, 59, true)]
    [InlineData(15, 45, 0, false)]   // two minutes from the end: not worth a socket
    public void It_starts_inside_the_window_only(int h, int mi, int s, bool due)
    {
        Assert.Equal(due, Due(Ist(FirstLateClose, h, mi, s)));
    }

    [Fact]
    public void A_failed_leg_waits_as_the_depth_recorders_does_and_starts_at_most_six_times()
    {
        var now = Ist(Friday, 11, 0);
        Assert.False(Due(now, new DhanDepth200LegRecord(1, now.AddSeconds(-59), false, false)));
        Assert.True(Due(now, new DhanDepth200LegRecord(1, now.AddSeconds(-60), false, false)));
        Assert.False(Due(now, new DhanDepth200LegRecord(DhanTradesSchedule.MaxStartsPerLeg, now.AddHours(-1), false, false)));
        Assert.False(Due(now, new DhanDepth200LegRecord(1, now.AddHours(-1), Running: true, Done: false)));
        Assert.Equal([0, 1, 2, 4, 8, 16, 16], Enumerable.Range(0, 7).Select(n => (int)DhanTradesSchedule.RetryAfter(n).TotalMinutes));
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
        Assert.Equal(exit, DhanTradesSchedule.ReadExit(code));
    }

    [Fact]
    public void Its_day_is_its_own_so_a_refusal_of_one_recorder_never_stops_the_other()
    {
        var trades = new DhanTradesState();
        var depth = new DhanDepth200State();
        depth.Started(Friday, 58875, Ist(Friday, 9, 13));
        depth.Ended(Friday, 58875, Ist(Friday, 9, 14), DhanDepth200Exit.Refused, "805");

        Assert.Equal("805", depth.StoppedBecause(Friday));
        Assert.Null(trades.StoppedBecause(Friday));
        Assert.Equal(DhanDepth200LegRecord.None, trades.Leg(Friday, 58875));
    }

    [Fact]
    public void The_command_line_is_the_one_the_python_recorder_reads()
    {
        var leg = Plan(FirstLateClose)!.Legs[0];
        Assert.Equal(
            ["-m", "market_data.live.dhan_trades", "--session", "2026-12-07", "--segment", "NSE_FNO", "--security-id", "58875",
             "--symbol", "NSE:NIFTY26DECFUT", "--until", "2026-12-07T10:17:00Z"],
            DhanTradesCommand.Arguments(FirstLateClose, leg));
        Assert.Equal("market_data", ForecastJobRunner.PackageOf(DhanTradesCommand.Arguments(FirstLateClose, leg)));
    }

    [Fact]
    public void The_outcome_line_names_why_a_leg_ended()
    {
        Assert.Equal("another trades recorder was still running.",
            DhanTradesScheduler.Describe(DhanDepth200Exit.Busy, new ForecastRunResult("exited with code 5", null)));
        Assert.Equal("Dhan sent no packet for the contract in the whole window. Last line: [dhan-trades] done",
            DhanTradesScheduler.Describe(DhanDepth200Exit.NothingStreamed, new ForecastRunResult("exited with code 3", "[dhan-trades] done")));
    }

    // ---------- the switch ----------

    private static ServiceProvider Wired(Dictionary<string, string?> values)
    {
        var services = new ServiceCollection();
        services.AddDhanProvider(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), new ProviderCatalogSeed(), new ProviderCredentialFallbacks());
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_switch_is_off_until_turned_on_and_the_env_flag_yields_to_appsettings()
    {
        Assert.False(new DhanSettings().Trades.Enabled);
        Assert.Equal("NIFTY", new DhanSettings().Trades.Underlying);

        using var off = Wired([]);
        Assert.False(off.GetRequiredService<IOptions<DhanSettings>>().Value.Trades.Enabled);

        using var on = Wired(new() { ["DHAN_TRADES_ENABLED"] = "true" });
        Assert.True(on.GetRequiredService<IOptions<DhanSettings>>().Value.Trades.Enabled);
        Assert.False(on.GetRequiredService<IOptions<DhanSettings>>().Value.Depth200.Enabled);   // a switch of its own

        using var pinned = Wired(new() { ["DHAN_TRADES_ENABLED"] = "true", ["Dhan:Trades:Enabled"] = "false" });
        Assert.False(pinned.GetRequiredService<IOptions<DhanSettings>>().Value.Trades.Enabled);
    }

    [Fact]
    public void The_two_recorders_days_are_two_singletons()
    {
        using var provider = Wired([]);
        var trades = provider.GetRequiredService<DhanTradesState>();
        Assert.Same(trades, provider.GetRequiredService<DhanTradesState>());
        Assert.NotSame(trades, provider.GetRequiredService<DhanDepth200State>());
    }

    // ---------- which contract ----------

    private static TradingDbContext Db() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"dhan-trades-{Guid.NewGuid():N}").Options);

    [Fact]
    public async Task The_plan_for_a_day_reads_the_sessions_and_the_depth_recorders_contracts()
    {
        await using var db = Db();
        foreach (var (symbol, expiry, dhan) in new[] { ("NSE:NIFTY26DECFUT", DecemberExpiry, "NSE_FNO:58875:FUTIDX"), ("NSE:NIFTY27JANFUT", new DateOnly(2027, 1, 25), "NSE_FNO:54749:FUTIDX") })
        {
            db.Instruments.Add(new Instrument { Symbol = symbol, Exchange = "NSE", InstrumentType = "FUT", Underlying = "NIFTY", ExpiryDate = expiry });
            db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = DhanProvider.Key, CanonicalSymbol = symbol, VendorSymbol = dhan });
        }
        await db.SaveChangesAsync();

        var plan = await DhanTradesScheduler.PlanForAsync(Sessions, new DhanDepth200Contracts(db), "NIFTY", DecemberExpiry, CancellationToken.None);

        Assert.Equal(["NSE:NIFTY26DECFUT", "NSE:NIFTY27JANFUT"], plan!.Legs.Select(l => l.Contract.Symbol));
        Assert.Equal(Ist(DecemberExpiry, 9, 0), plan.Legs[0].FromUtc);
        Assert.Null(await DhanTradesScheduler.PlanForAsync(Sessions, new DhanDepth200Contracts(db), "NIFTY", Christmas, CancellationToken.None));
    }

    // ---------- what it stores ----------

    private static readonly DateTime T0 = Ist(FirstLateClose, 9, 15);

    private static DhanTradeRowIn Snapshot(long seq, DateTime at, long volume = 1_000) =>
        new(at, "snapshot", seq, 1, Code: 8, Price: 2601235, Quantity: 75, TradeTime: 1796615100, Volume: volume,
            Bid: 2601230, BidQuantity: 650, Ask: 2601240, AskQuantity: 325);

    private static DhanTradeRowIn Trade(long seq, DateTime at, long volume, long? delta, int quantity = 75, int price = 2601250) =>
        new(at, "trade", seq, 1, Code: 8, Price: price, Quantity: quantity, TradeTime: 1796615101, Volume: volume, VolumeDelta: delta,
            Bid: 2601240, BidQuantity: 130, Ask: 2601260, AskQuantity: 325, PriorBid: 2601220, PriorAsk: 2601240);

    private static DhanTradesBatch Batch(params DhanTradeRowIn[] rows) => new(FirstLateClose, "NSE:NIFTY26DECFUT", "NSE_FNO", 58875, rows);

    [Fact]
    public void A_batch_as_the_python_recorder_posts_it_binds_and_validates()
    {
        // Printed by market_data/live/dhan_trades.py (TradesRecorder._on_frame, batch_body) for
        // a subscribe snapshot, a book-only packet and a packet that carried 375 in one delta.
        const string posted = """
            {"session": "2026-12-07", "symbol": "NSE:NIFTY26DECFUT", "segment": "NSE_FNO", "securityId": 58875, "rows": [
             {"receivedUtc": "2026-12-07T03:45:00.250000Z", "kind": "snapshot", "connection": 1, "code": 8, "price": 2601235,
              "quantity": 75, "tradeTime": 1796615100, "tradeUtc": "2026-12-07T03:45:00Z", "volume": 1000, "avgPrice": 2600515,
              "buyQuantity": 120000, "sellQuantity": 95000, "bid": 2601230, "bidQuantity": 650, "ask": 2601240, "askQuantity": 325,
              "note": "first packet of connection 1", "seq": 1},
             {"receivedUtc": "2026-12-07T03:45:00.580500Z", "kind": "trade", "connection": 1, "code": 8, "price": 2601250,
              "quantity": 75, "tradeTime": 1796615101, "tradeUtc": "2026-12-07T03:45:01Z", "volume": 1375, "volumeDelta": 375,
              "avgPrice": 2600515, "buyQuantity": 120000, "sellQuantity": 95000, "priorBid": 2601220, "priorAsk": 2601240,
              "bid": 2601240, "bidQuantity": 130, "ask": 2601260, "askQuantity": 325, "seq": 2}]}
            """;
        var batch = JsonSerializer.Deserialize<DhanTradesBatch>(posted, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var rows = DhanTradesStore.ToRows(batch);

        Assert.Equal((FirstLateClose, 58875L, "NSE_FNO"), (batch.Session, batch.SecurityId, batch.Segment));
        var (snapshot, trade) = (rows[0], rows[1]);
        Assert.Equal(("snapshot", (long?)null, (int?)null), (snapshot.Kind, snapshot.VolumeDelta, snapshot.PriorBidPaise));
        Assert.Equal(new DateTime(2026, 12, 7, 3, 45, 0, 580, DateTimeKind.Utc).AddTicks(5000), trade.ReceivedUtc);
        Assert.Equal(DateTimeKind.Utc, trade.ReceivedUtc.Kind);
        Assert.Equal(new DateTime(2026, 12, 7, 3, 45, 1, DateTimeKind.Utc), trade.TradeTimeUtc);
        Assert.Equal(DateTimeKind.Utc, trade.TradeTimeUtc!.Value.Kind);
        Assert.Equal((2601250, 75, 1375L, 375L, (short?)8), (trade.LastPricePaise, trade.LastQuantity, trade.Volume, trade.VolumeDelta, trade.ResponseCode));
        Assert.Equal((2601220, 2601240, 2601240, 2601260), (trade.PriorBidPaise, trade.PriorAskPaise, trade.BidPricePaise, trade.AskPricePaise));
        Assert.Equal((1796615101L, 2600515, 120000L, 95000L), (trade.TradeTimeRaw, trade.AvgPricePaise, trade.TotalBuyQuantity, trade.TotalSellQuantity));
    }

    [Fact]
    public async Task Rows_are_stored_and_a_batch_posted_twice_stores_nothing_new()
    {
        await using var db = Db();
        var store = new DhanTradesStore(db);
        var batch = Batch(Snapshot(1, T0), Trade(2, T0.AddMilliseconds(300), 1_375, 375));

        Assert.Equal(2, await store.StoreAsync(batch));
        Assert.Equal(0, await store.StoreAsync(batch));

        var trade = await db.DhanTradePackets.AsNoTracking().SingleAsync(p => p.Kind == "trade");
        Assert.Equal((FirstLateClose, 58875L, "NSE_FNO", "NSE:NIFTY26DECFUT", 2L, (short)1),
            (trade.SessionDate, trade.SecurityId, trade.ExchangeSegment, trade.Symbol, trade.Seq, trade.Connection));
        Assert.Equal(DateTimeKind.Utc, trade.ReceivedUtc.Kind);
        Assert.Equal(58875, await store.LatestSecurityIdAsync());
        Assert.Empty(await store.ChunkSizesAsync());     // not TimescaleDB here
    }

    [Fact]
    public async Task Two_packets_of_one_frame_share_their_time_and_are_told_apart_by_seq()
    {
        await using var db = Db();
        var store = new DhanTradesStore(db);
        Assert.Equal(2, await store.StoreAsync(Batch(Snapshot(1, T0), Trade(2, T0, 1_075, 75))));
        Assert.Throws<DhanTradesBatchException>(() => DhanTradesStore.ToRows(Batch(Snapshot(1, T0), Trade(1, T0, 1_075, 75))));
    }

    public static TheoryData<string, DhanTradeRowIn> BadRows => new()
    {
        { "kind", new DhanTradeRowIn(T0, "quote", 1, 1, Code: 8, Volume: 1) },
        { "seq", Trade(0, T0, 1_000, 0) },
        { "connection", Trade(1, T0, 1_000, 0) with { Connection = 0 } },
        { "a trade from a packet that carries none", Trade(1, T0, 1_000, 0) with { Code = 6 } },
        { "a trade without the day's volume", Trade(1, T0, 1_000, 0) with { Volume = null } },
        { "a negative delta", Trade(1, T0, 1_000, -75) },
        { "a delta above the day's volume", Trade(1, T0, 1_000, 1_075) },
        { "a snapshot with a delta", Snapshot(1, T0) with { VolumeDelta = 75 } },
        { "a snapshot with a prior quote", Snapshot(1, T0) with { PriorBid = 2601220 } },
        { "a last quantity past 16 bits", Trade(1, T0, 100_000, 70_000, quantity: 70_000) },
        { "a zero price", Trade(1, T0, 1_000, 0, price: 0) },
        { "a negative bid quantity", Trade(1, T0, 1_000, 0) with { BidQuantity = -1 } },
        { "raw not base64", new DhanTradeRowIn(T0, "unknown", 1, 1, Raw: "not base64!") },
        { "an unknown packet without its bytes", new DhanTradeRowIn(T0, "unknown", 1, 1, Code: 99) },
        { "a disconnect without its bytes", new DhanTradeRowIn(T0, "disconnect", 1, 1, Code: 50, Reason: 805) },
    };

    [Theory]
    [MemberData(nameof(BadRows))]
    public async Task A_batch_with_one_bad_row_is_refused_whole(string why, DhanTradeRowIn bad)
    {
        await using var db = Db();
        var good = Snapshot(1, T0);
        var ex = await Assert.ThrowsAsync<DhanTradesBatchException>(() => new DhanTradesStore(db).StoreAsync(Batch(good, bad with { ReceivedUtc = T0.AddSeconds(1) })));
        Assert.StartsWith("Row 1:", ex.Message);
        Assert.Equal(0, await db.DhanTradePackets.CountAsync());
        Assert.NotNull(why);
    }

    [Fact]
    public void A_batch_must_name_its_instrument_and_stay_within_its_size()
    {
        var row = Snapshot(1, T0);
        Assert.Throws<DhanTradesBatchException>(() => DhanTradesStore.ToRows(new DhanTradesBatch(FirstLateClose, "NSE:NIFTY-INDEX", "IDX_I", 13, [row])));
        Assert.Throws<DhanTradesBatchException>(() => DhanTradesStore.ToRows(new DhanTradesBatch(FirstLateClose, "NSE:USDINR26DECFUT", "NSE_CURRENCY", 1, [row])));
        Assert.Throws<DhanTradesBatchException>(() => DhanTradesStore.ToRows(new DhanTradesBatch(FirstLateClose, "NSE:NIFTY26DECFUT", "NSE_FNO", 0, [row])));
        Assert.Throws<DhanTradesBatchException>(() => DhanTradesStore.ToRows(new DhanTradesBatch(FirstLateClose, " ", "NSE_FNO", 58875, [row])));
        Assert.Throws<DhanTradesBatchException>(() => DhanTradesStore.ToRows(Batch(Enumerable.Range(1, DhanTradesStore.MaxBatch + 1)
            .Select(i => Trade(i, T0.AddMilliseconds(i), 1_000, 0)).ToArray())));
        Assert.Empty(DhanTradesStore.ToRows(Batch()));
    }

    [Fact]
    public void A_disconnect_keeps_its_bytes_and_its_reason()
    {
        byte[] bytes = [50, 10, 0, 2, 251, 229, 0, 0, 37, 3];
        var row = Assert.Single(DhanTradesStore.ToRows(Batch(new DhanTradeRowIn(T0, "disconnect", 1, 1, Code: 50, Raw: Convert.ToBase64String(bytes), Reason: 805))));
        Assert.Equal(((short?)50, (int?)805, (long?)null), (row.ResponseCode, row.ReasonCode, row.Volume));
        Assert.Equal(bytes, row.Raw);
    }

    [Fact]
    public async Task The_day_says_per_contract_how_much_volume_has_a_price_and_how_much_came_merged()
    {
        await using var db = Db();
        var store = new DhanTradesStore(db);
        await store.StoreAsync(Batch(
            Snapshot(1, T0, volume: 1_000),
            Trade(2, T0.AddSeconds(1), 1_075, 75),                       // one trade
            Trade(3, T0.AddSeconds(2), 1_400, 325, quantity: 25),        // several, as one delta
            Trade(4, T0.AddSeconds(3), 300, null),                       // a restarted count
            Trade(5, T0.AddSeconds(4), 450, 150, quantity: 150)));
        await store.StoreAsync(new DhanTradesBatch(FirstLateClose, "NSE:NIFTY27JANFUT", "NSE_FNO", 54749, [Snapshot(1, T0.AddHours(6), volume: 90)]));
        await store.StoreAsync(new DhanTradesBatch(Friday, "NSE:NIFTY26DECFUT", "NSE_FNO", 58875, [Snapshot(1, Ist(Friday, 10, 0))]));   // another day

        var day = await store.CountsAsync(FirstLateClose);

        Assert.Equal([58875L, 54749L], day.Select(c => c.SecurityId));
        var december = day[0];
        Assert.Equal("NSE:NIFTY26DECFUT", december.Symbol);
        Assert.Equal([("snapshot", 1), ("trade", 4)], december.Rows.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => (r.Key, r.Value)));
        Assert.Equal((T0, T0.AddSeconds(4)), (december.FirstUtc, december.LastUtc));
        Assert.Equal((450L, 550L, 1, 325L, 1), (december.LastVolume!.Value, december.VolumePlaced, december.MergedPackets, december.MergedVolume, december.UnplacedTrades));
        Assert.Equal((90L, 0L), (day[1].LastVolume!.Value, day[1].VolumePlaced));
        Assert.Empty(await store.CountsAsync(Christmas));
    }

    [Fact]
    public async Task A_range_is_every_row_inside_it_in_the_order_it_arrived()
    {
        await using var db = Db();
        var store = new DhanTradesStore(db);
        await store.StoreAsync(Batch(
            Snapshot(1, T0),
            Trade(2, T0.AddSeconds(10), 1_075, 75),
            Trade(3, T0.AddSeconds(40), 1_150, 75),
            Trade(4, T0.AddSeconds(40), 1_225, 75),
            Trade(5, T0.AddSeconds(70), 1_300, 75)));

        var range = await store.ReadAsync(58875, T0.AddSeconds(30), T0.AddSeconds(60), maxRows: 10);

        Assert.Equal([3L, 4L], range.Rows.Select(r => r.Seq));
        Assert.False(range.Truncated);
        Assert.Equal("NSE:NIFTY26DECFUT", range.Symbol);

        // Rows 3 and 4 came in one frame: a page of two would cut between them, and the
        // next page (after the last row's time) would never see 4. The cut time goes
        // whole to the next page.
        var capped = await store.ReadAsync(58875, T0, T0.AddSeconds(60), maxRows: 2);
        Assert.True(capped.Truncated);
        Assert.Equal([2L], capped.Rows.Select(r => r.Seq));
        var next = await store.ReadAsync(58875, capped.Rows[^1].ReceivedUtc, T0.AddSeconds(60), maxRows: 2);
        Assert.False(next.Truncated);
        Assert.Equal([3L, 4L], next.Rows.Select(r => r.Seq));
    }
}
