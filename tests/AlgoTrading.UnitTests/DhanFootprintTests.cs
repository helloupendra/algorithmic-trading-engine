using System.Text.Json;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The footprint chart built from the trades recorder's rows: which side
/// started a trade (the quote rule, then the tick rule, never a side for the
/// pre-open auction), a packet carrying several trades placed whole at its
/// price, volume with no price counted rather than placed, price rows, IST bar
/// edges, a window that matches the whole day, and the endpoint around it.
/// </summary>
/// <remarks>
/// Monday 7 Dec 2026, the NIFTY December future (58875) at about ₹26,012, prices
/// in paise. The derivatives open at 09:15 IST, 03:45 UTC.
/// </remarks>
public class DhanFootprintTests
{
    private static readonly DateOnly Monday = new(2026, 12, 7);
    private static readonly DateOnly Friday = new(2026, 12, 4);
    private static readonly DateOnly Christmas = new(2026, 12, 25);
    private static readonly DateTime Open = Ist(9, 15);

    private static DateTime Ist(int h, int mi, int s = 0, int ms = 0, DateOnly? day = null)
    {
        var d = day ?? Monday;
        return new DateTime(d.Year, d.Month, d.Day, h, mi, s, ms, DateTimeKind.Utc).AddMinutes(-330);
    }

    private static DhanFootprintOptions Day(int barMinutes = 5, int stepPaise = 100, DateTime? openUtc = null) =>
        new(barMinutes, stepPaise, IstTime.StartOfDayUtc(Monday), IstTime.StartOfDayUtc(Monday.AddDays(1)), openUtc ?? Open);

    /// <summary>Rows as the recorder stores them: each trade adds its delta to the day's counter.</summary>
    private sealed class Tape
    {
        private long _volume;
        private long _seq;
        public List<DhanFootprintRow> Rows { get; } = [];

        public Tape Snapshot(DateTime at, int price, long volume)
        {
            _volume = volume;
            Rows.Add(new DhanFootprintRow(at, ++_seq, DhanTradePacketKinds.Snapshot, price, 75, null, volume, null, null, null));
            return this;
        }

        public Tape Trade(DateTime at, int price, long delta, int? bid = null, int? ask = null, int quantity = 75, DateTime? tradeUtc = null)
        {
            _volume += delta;
            Rows.Add(new DhanFootprintRow(at, ++_seq, DhanTradePacketKinds.Trade, price, quantity, tradeUtc ?? at, _volume, delta, bid, ask));
            return this;
        }

        /// <summary>A trade row whose delta is empty: its count, <paramref name="volume"/>, is below the packet before's.</summary>
        public Tape Fell(DateTime at, int price, long volume)
        {
            _volume = volume;
            Rows.Add(new DhanFootprintRow(at, ++_seq, DhanTradePacketKinds.Trade, price, 75, at, volume, null, 2601190, 2601200));
            return this;
        }

        /// <summary>Volume traded in rows that never reached the table (a hole in Seq).</summary>
        public Tape Lost(long volume)
        {
            _volume += volume;
            _seq++;
            return this;
        }

        public DhanFootprintResult Build(DhanFootprintOptions? options = null) => DhanFootprint.Build(Rows, options ?? Day());
    }

    // ---------- which side started it ----------

    [Theory]
    [InlineData(2601200, 2601190, 2601200, DhanAggressor.Buy)]      // at the ask
    [InlineData(2601210, 2601190, 2601200, DhanAggressor.Buy)]      // through it
    [InlineData(2601190, 2601190, 2601200, DhanAggressor.Sell)]     // at the bid
    [InlineData(2601180, 2601190, 2601200, DhanAggressor.Sell)]     // through it
    [InlineData(2601200, null, 2601200, DhanAggressor.Buy)]         // only an ask
    [InlineData(2601190, 2601190, null, DhanAggressor.Sell)]        // only a bid
    [InlineData(2601195, 2601190, 2601200, null)]                   // inside the spread
    [InlineData(2601195, null, 2601200, null)]
    [InlineData(2601200, 2601200, 2601200, null)]                   // a locked quote
    [InlineData(2601200, 2601210, 2601200, null)]                   // a crossed one
    [InlineData(2601200, null, null, null)]                         // no quote at all
    public void The_quote_rule_reads_the_quote_the_trade_met(int price, int? bid, int? ask, DhanAggressor? side)
    {
        Assert.Equal(side, DhanFootprint.QuoteSide(price, bid, ask));
    }

    [Fact]
    public void The_tick_rule_compares_with_the_last_different_price()
    {
        var tick = new DhanFootprint.TickRule();
        Assert.Equal(DhanAggressor.Unknown, tick.Side(2601200));    // nothing traded yet
        tick.See(2601200);
        Assert.Equal(DhanAggressor.Unknown, tick.Side(2601200));    // the same price, nothing before it
        Assert.Equal(DhanAggressor.Buy, tick.Side(2601210));
        tick.See(2601210);
        Assert.Equal(DhanAggressor.Buy, tick.Side(2601210));        // a zero tick takes the last move's side
        Assert.Equal(DhanAggressor.Sell, tick.Side(2601205));
        tick.See(2601205);
        tick.See(2601205);
        Assert.Equal(DhanAggressor.Sell, tick.Side(2601205));
        Assert.Equal(DhanAggressor.Buy, tick.Side(2601220));
    }

    [Fact]
    public void Inside_the_quote_or_without_one_the_tick_rule_decides_and_what_it_cannot_stays_unknown()
    {
        var footprint = new Tape()
            .Trade(Ist(9, 15, 1), 2601200, 75)                                     // nothing before it, no quote
            .Trade(Ist(9, 15, 2), 2601210, 150)                                    // up from the last price, no quote
            .Trade(Ist(9, 15, 3), 2601210, 75, bid: 2601200, ask: 2601220)         // inside the spread, a zero tick after a rise
            .Trade(Ist(9, 15, 4), 2601200, 300, bid: 2601200, ask: 2601220)        // at the bid
            .Build();

        var t = footprint.Totals;
        Assert.Equal((225L, 300L, 75L), (t.Buy, t.Sell, t.Unknown));
        Assert.Equal((300L, 225L, 0L, 75L), (t.ByQuote, t.ByTick, t.Auction, t.Undecided));
        var bar = Assert.Single(footprint.Bars);
        Assert.Equal((225L, 300L, 75L, -75L), (bar.Buy, bar.Sell, bar.Unknown, bar.Delta));
    }

    [Fact]
    public void A_snapshot_price_is_a_traded_price_the_tick_rule_starts_from()
    {
        var footprint = new Tape()
            .Snapshot(Ist(9, 0), 2601300, 0)
            .Trade(Ist(9, 15, 1), 2601250, 75)
            .Build();

        Assert.Equal(75L, footprint.Totals.Sell);
    }

    [Fact]
    public void The_pre_open_auction_has_no_side()
    {
        var footprint = new Tape()
            .Snapshot(Ist(9, 0, 1), 2601000, 0)
            .Trade(Ist(9, 8, 2), 2601200, 1_500, bid: 2601100, ask: 2601200)                               // the auction's trade, sent at once
            .Trade(Ist(9, 15, 0, 200), 2601200, 600, bid: 2601100, ask: 2601200, tradeUtc: Ist(9, 8))      // sent only at the open
            .Trade(Ist(9, 15, 2), 2601210, 75, bid: 2601200, ask: 2601210)
            .Trade(Ist(9, 15, 3), 2601210, 75, bid: 2601200, ask: 2601210, tradeUtc: Ist(3, 45, 3))        // a misread stamp, not the auction
            .Build();

        var t = footprint.Totals;
        Assert.Equal((2_100L, 2_100L, 150L), (t.Auction, t.Unknown, t.Buy));
        Assert.Equal([Ist(9, 5), Ist(9, 15)], footprint.Bars.Select(b => b.StartUtc));
        Assert.Equal((0L, 0L, 1_500L), (footprint.Bars[0].Buy, footprint.Bars[0].Sell, footprint.Bars[0].Unknown));

        // Without the session's open (a day the calendar does not trade) the rules read it as any other trade.
        var noOpen = new Tape()
            .Trade(Ist(9, 8, 2), 2601200, 1_500, bid: 2601100, ask: 2601200)
            .Build(Day() with { OpenUtc = null });
        Assert.Equal((1_500L, 0L), (noOpen.Totals.Buy, noOpen.Totals.Auction));
    }

    /// <summary>28 Dec 2026 as recorded: the count goes up and down at the day before's 25,277 until the auction trades at 25,355.</summary>
    [Fact]
    public void Before_the_auction_matches_the_feed_repeats_yesterdays_price_and_that_is_no_trade()
    {
        DhanFootprintRow Row(DateTime at, long seq, int price, long volume, long? delta, DateTime? tradeUtc, string kind = DhanTradePacketKinds.Trade) =>
            new(at, seq, kind, price, 65, tradeUtc, volume, delta, null, null);
        DhanFootprintRow[] rows =
        [
            Row(Ist(9, 0, 1), 1, 2527700, 130, null, null, DhanTradePacketKinds.Snapshot),
            Row(Ist(9, 8, 14), 2, 2527700, 4_355, 4_225, null),
            Row(Ist(9, 8, 18), 3, 2527700, 4_290, null, null),
            Row(Ist(9, 9, 29), 4, 2527700, 5_525, 1_235, null),
            Row(Ist(9, 9, 32), 5, 2535500, 5_525, 0, Ist(9, 9, 32)),
            Row(Ist(9, 15, 0, 500), 6, 2535500, 9_620, 4_095, Ist(9, 15)),
        ];
        var footprint = DhanFootprint.Build(rows, Day());

        Assert.Equal((2535500, 2535500), (footprint.Bars.Min(b => b.LowPaise), footprint.Bars.Max(b => b.HighPaise)));
        var t = footprint.Totals;
        Assert.Equal((5_525L, 9_620L, 0L, 9_620L), (t.Auction, t.Placed, t.Unplaced, t.DayVolume));
        Assert.Equal(Ist(9, 9, 32), t.FirstUtc);
    }

    // ---------- several trades in one packet ----------

    [Fact]
    public void A_packet_carrying_several_trades_places_its_whole_delta_at_its_price_with_one_side()
    {
        var footprint = new Tape()
            .Snapshot(Ist(9, 14), 2601200, 0)
            .Trade(Ist(9, 15, 1), 2601250, 375, bid: 2601200, ask: 2601250, quantity: 75)   // five lots in one delta: merged
            .Trade(Ist(9, 15, 2), 2601250, 75, bid: 2601240, ask: 2601260, quantity: 75)    // one trade
            .Trade(Ist(9, 15, 3), 2601240, 150, bid: 2601240, ask: 2601250, quantity: 150)  // one trade of two lots
            .Build();

        var bar = Assert.Single(footprint.Bars);
        var level = Assert.Single(bar.Levels);
        Assert.Equal((2601200, 450L, 150L, 0L), (level.PricePaise, level.Buy, level.Sell, level.Unknown));
        Assert.Equal((3, 1, 375L), (bar.Packets, bar.MergedPackets, bar.MergedVolume));
        var t = footprint.Totals;
        Assert.Equal((3, 1, 375L, 600L), (t.Packets, t.MergedPackets, t.MergedVolume, t.Placed));
    }

    // ---------- volume with no price ----------

    [Fact]
    public void Snapshots_restarts_and_lost_rows_place_nothing_and_are_counted_as_unplaced()
    {
        var footprint = new Tape()
            .Snapshot(Ist(10, 0), 2601200, 1_000)               // traded before the recorder started
            .Trade(Ist(10, 0, 1), 2601210, 75, ask: 2601210)
            .Snapshot(Ist(10, 2), 2601300, 1_500)               // a reconnect: 425 traded while the socket was down
            .Trade(Ist(10, 2, 1), 2601310, 75, ask: 2601310)
            .Lost(150)                                          // rows that went to the recorder's file
            .Trade(Ist(10, 2, 3), 2601310, 75, ask: 2601310)
            .Fell(Ist(10, 3), 2601320, 300)                     // Dhan's count started again
            .Build();

        var t = footprint.Totals;
        Assert.Equal(225L, t.Placed);
        Assert.Equal((1_000L + 425 + 150 + 300, 1_000L), (t.Unplaced, t.UnplacedAtStart));
        Assert.Equal(300L, t.DayVolume);
        Assert.Equal(225L, footprint.Bars.Sum(b => b.Volume));
        Assert.Equal(2601310, footprint.Bars[0].ClosePaise);   // the restart's price placed nothing, so it is no close
    }

    [Fact]
    public void A_late_packet_with_a_slightly_lower_count_is_no_restart()
    {
        // 30 Dec 2026, 14:16:25: 455 behind the packet before it, and the next one past both.
        var tape = new Tape()
            .Snapshot(Ist(14, 16), 2525500, 4_189_000)
            .Trade(Ist(14, 16, 25), 2525500, 770)
            .Fell(Ist(14, 16, 25, 120), 2525500, 4_189_315)
            .Trade(Ist(14, 16, 26), 2525110, 845);

        var t = tape.Build().Totals;
        Assert.Equal((4_189_000L, 4_189_000L), (t.Unplaced, t.UnplacedAtStart));   // only what traded before the first packet
        Assert.Equal(4_190_160L, t.DayVolume);

        // A late packet just before a reconnect: the gap is counted from the highest count, not the late one.
        t = tape.Fell(Ist(14, 17), 2525100, 4_190_095).Build().Totals;
        Assert.Equal((4_189_000L, 4_190_160L), (t.Unplaced, t.DayVolume!.Value));
        t = tape.Snapshot(Ist(14, 18), 2525200, 4_191_160).Build().Totals;
        Assert.Equal((4_189_000L + 1_000, 4_191_160L), (t.Unplaced, t.DayVolume!.Value));
    }

    [Fact]
    public void A_restarted_count_is_followed_from_where_it_starts_again()
    {
        var footprint = new Tape()
            .Snapshot(Ist(11, 0), 2601200, 2_000_000)
            .Trade(Ist(11, 0, 1), 2601210, 75, ask: 2601210)
            .Fell(Ist(11, 1), 2601200, 300)                     // the count since the restart has no price
            .Trade(Ist(11, 1, 1), 2601210, 75, ask: 2601210)
            .Snapshot(Ist(11, 3), 2601300, 1_000)               // a reconnect: 625 more on the new count
            .Build();

        var t = footprint.Totals;
        Assert.Equal(150L, t.Placed);
        Assert.Equal((2_000_000L + 300 + 625, 2_000_000L), (t.Unplaced, t.UnplacedAtStart));
        Assert.Equal(1_000L, t.DayVolume);
    }

    [Theory]
    [InlineData(911_430, 911_950, false)]       // 24 Dec 2026, 10:54:26: 520 behind
    [InlineData(4_189_315, 4_189_770, false)]   // 30 Dec 2026, 14:16:25
    [InlineData(1_000, 1_000, false)]           // no fall
    [InlineData(1_065, 1_000, false)]
    [InlineData(0, 1_000, true)]
    [InlineData(300, 1_875, true)]
    [InlineData(120_000, 4_000_000, true)]      // seen some time after it started again
    public void A_count_that_starts_again_is_told_from_a_late_packet(long volume, long before, bool restarted)
    {
        Assert.Equal(restarted, DhanFootprint.Restarted(volume, before));
    }

    // ---------- price rows and bars ----------

    [Fact]
    public void Prices_fall_in_rows_of_the_step_and_the_point_of_control_is_the_busiest_row()
    {
        var footprint = new Tape()
            .Trade(Ist(9, 15, 1), 2601210, 75, ask: 2601210)      // ₹26,012.10
            .Trade(Ist(9, 15, 2), 2601290, 150, ask: 2601290)     // ₹26,012.90: the same ₹1 row
            .Trade(Ist(9, 15, 3), 2601300, 150, bid: 2601300)     // ₹26,013.00: the next
            .Trade(Ist(9, 15, 4), 2601350, 150, ask: 2601350)
            .Trade(Ist(9, 15, 5), 2601195, 75, bid: 2601195)      // ₹26,011.95: the row below
            .Build(Day(stepPaise: 100));

        var bar = Assert.Single(footprint.Bars);
        Assert.Equal([2601100, 2601200, 2601300], bar.Levels.Select(l => l.PricePaise));
        Assert.Equal([(0L, 75L), (225L, 0L), (150L, 150L)], bar.Levels.Select(l => (l.Buy, l.Sell)));
        Assert.Equal(2601300, bar.PocPaise);
        Assert.Equal((2601210, 2601350, 2601195, 2601195), (bar.OpenPaise, bar.HighPaise, bar.LowPaise, bar.ClosePaise));
        Assert.Equal(5, footprint.Totals.TickPaise);

        // Finer rows, and a tie for the most volume goes to the lower row.
        var fine = new Tape()
            .Trade(Ist(9, 15, 1), 2601210, 150, ask: 2601210)
            .Trade(Ist(9, 15, 2), 2601260, 150, ask: 2601260)
            .Build(Day(stepPaise: 50));
        var fineBar = Assert.Single(fine.Bars);
        Assert.Equal([2601200, 2601250], fineBar.Levels.Select(l => l.PricePaise));
        Assert.Equal(2601200, fineBar.PocPaise);
        Assert.Equal(10, fine.Totals.TickPaise);
    }

    [Theory]
    [InlineData(9, 19, 59, 999, 5, 9, 15)]
    [InlineData(9, 20, 0, 0, 5, 9, 20)]
    [InlineData(9, 17, 59, 999, 3, 9, 15)]
    [InlineData(9, 18, 0, 0, 3, 9, 18)]
    [InlineData(9, 29, 59, 999, 15, 9, 15)]
    [InlineData(9, 30, 0, 0, 15, 9, 30)]
    [InlineData(15, 44, 30, 0, 1, 15, 44)]
    [InlineData(9, 8, 2, 0, 15, 9, 0)]
    public void Bars_are_IST_clock_buckets_from_the_open(int h, int mi, int s, int ms, int barMinutes, int barH, int barMi)
    {
        Assert.Equal(Ist(barH, barMi), DhanFootprint.BarStartUtc(Ist(h, mi, s, ms), barMinutes));
        Assert.Equal(DateTimeKind.Utc, DhanFootprint.BarStartUtc(Ist(h, mi, s, ms), barMinutes).Kind);
    }

    [Fact]
    public void A_row_belongs_to_the_bar_it_arrived_in_and_a_bar_with_nothing_placed_is_left_out()
    {
        var footprint = new Tape()
            .Trade(Ist(9, 19, 59, 999), 2601200, 75, ask: 2601200)
            .Trade(Ist(9, 20), 2601210, 75, ask: 2601210)
            .Snapshot(Ist(9, 27), 2601300, 2_000)                   // a reconnect in the 09:25 bar: nothing placed there
            .Trade(Ist(9, 31), 2601290, 75, bid: 2601290)
            .Build();

        Assert.Equal([Ist(9, 15), Ist(9, 20), Ist(9, 30)], footprint.Bars.Select(b => b.StartUtc));
    }

    [Fact]
    public void An_empty_day_has_no_bars_and_nothing_counted()
    {
        var footprint = DhanFootprint.Build([], Day());

        Assert.Empty(footprint.Bars);
        Assert.Equal(DhanFootprintTotals.Empty, footprint.Totals);
        Assert.Null(footprint.Totals.DayVolume);
        Assert.Null(footprint.Totals.TickPaise);

        // A day of snapshots only (connected, nothing traded since) still says what it saw.
        var quiet = new Tape().Snapshot(Ist(9, 15), 2601200, 0).Snapshot(Ist(9, 25), 2601200, 0).Build();
        Assert.Empty(quiet.Bars);
        Assert.Equal((0L, 0L, 0L), (quiet.Totals.Placed, quiet.Totals.Unplaced, quiet.Totals.DayVolume!.Value));
        Assert.Equal(Ist(9, 15), quiet.Totals.FirstUtc);

        // Before the open, with nothing matched yet, there is nothing to say.
        Assert.Equal(DhanFootprintTotals.Empty, new Tape().Snapshot(Ist(9, 0), 2601200, 0).Snapshot(Ist(9, 7), 2601200, 1_300).Build().Totals);
    }

    [Fact]
    public void A_window_gives_each_bar_what_the_whole_day_gives_it()
    {
        var tape = new Tape()
            .Snapshot(Ist(9, 14), 2601200, 500)
            .Trade(Ist(9, 16), 2601210, 75, ask: 2601210)
            .Trade(Ist(9, 19), 2601220, 75)                         // no quote: the tick rule
            .Snapshot(Ist(9, 21), 2601230, 800)                     // a reconnect inside the window: 150 unplaced
            .Trade(Ist(9, 21, 1), 2601230, 150)                     // a zero tick after the rise
            .Trade(Ist(9, 24), 2601200, 75, bid: 2601200, ask: 2601210)
            .Trade(Ist(9, 26), 2601190, 75, bid: 2601190, ask: 2601200);

        var day = tape.Build();
        var window = tape.Build(Day() with { FromUtc = Ist(9, 20), ToUtc = Ist(9, 25) });

        var bar = Assert.Single(window.Bars);
        Assert.Equal(JsonSerializer.Serialize(day.Bars[1]), JsonSerializer.Serialize(bar));
        Assert.Equal((150L, 75L, 150L, 0L), (bar.Buy, bar.Sell, window.Totals.Unplaced, window.Totals.UnplacedAtStart));
        Assert.Equal((800L + 150 + 75, Ist(9, 21)), (window.Totals.DayVolume!.Value, window.Totals.FirstUtc!.Value));
    }

    [Fact]
    public void Only_the_bar_sizes_and_steps_offered_are_built()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DhanFootprint.Build([], Day(barMinutes: 2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => DhanFootprint.Build([], Day(stepPaise: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => DhanFootprint.Build([], Day(stepPaise: DhanFootprint.MaxStepPaise + 1)));
        Assert.Equal([50, 100, 100, 200], DhanFootprint.BarSizes.Select(DhanFootprint.DefaultStepPaise));
    }

    // ---------- the endpoint ----------

    private static TradingDbContext Db() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"dhan-footprint-{Guid.NewGuid():N}").Options);

    private static DhanTradeRowIn Row(string kind, long seq, DateTime at, long volume, long? delta = null, int price = 2601200, int? priorBid = null, int? priorAsk = null) =>
        new(at, kind, seq, 1, Code: 8, Price: price, Quantity: 75, TradeTime: 0, TradeUtc: at, Volume: volume, VolumeDelta: delta,
            PriorBid: priorBid, PriorAsk: priorAsk);

    private static async Task<IActionResult> Footprint(TradingDbContext db, DateOnly? date = null, DateTimeOffset? from = null, DateTimeOffset? to = null,
        int barMinutes = 5, decimal? step = null, long? securityId = null)
    {
        var sessions = new MarketSessionService(new MarketIntelligenceTestKit.Calendar(Christmas));
        var settings = new PortfolioTestKit.Monitor<DhanSettings>(new DhanSettings());
        return await new DhanController(null!, null!, null!, null!, null!, null!).TradesFootprint(
            new DhanTradesStore(db), settings, sessions, new DhanDepth200Contracts(db), securityId, date, from, to, barMinutes, step, CancellationToken.None);
    }

    private static JsonElement Json(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task The_endpoint_builds_the_session_on_the_server_with_its_days_and_contracts()
    {
        await using var db = Db();
        var store = new DhanTradesStore(db);
        await store.StoreAsync(new DhanTradesBatch(Monday, "NSE:NIFTY26DECFUT", "NSE_FNO", 58875,
        [
            Row("snapshot", 1, Ist(9, 0), 1_000),
            Row("trade", 2, Ist(9, 15, 1), 1_075, 75, 2601210, 2601200, 2601210),
            Row("trade", 3, Ist(9, 16), 1_450, 375, 2601200, 2601200, 2601210),
            Row("trade", 4, Ist(9, 21), 1_525, 75, 2601350, 2601300, 2601350),
        ]));
        await store.StoreAsync(new DhanTradesBatch(Friday, "NSE:NIFTY26DECFUT", "NSE_FNO", 58875, [Row("snapshot", 1, Ist(10, 0, day: Friday), 9_000)]));

        var json = Json(await Footprint(db, date: Monday, step: 1m));

        Assert.Equal((58875L, "NSE:NIFTY26DECFUT", "2026-12-07"), (json.GetProperty("securityId").GetInt64(), json.GetProperty("symbol").GetString(), json.GetProperty("session").GetString()));
        Assert.Equal((5, 1m), (json.GetProperty("barMinutes").GetInt32(), json.GetProperty("step").GetDecimal()));
        Assert.Equal(["2026-12-07", "2026-12-04"], json.GetProperty("sessions").EnumerateArray().Select(d => d.GetString()));
        var contract = Assert.Single(json.GetProperty("contracts").EnumerateArray());
        Assert.Equal((58875L, 4), (contract.GetProperty("securityId").GetInt64(), contract.GetProperty("rows").GetInt32()));

        var bars = json.GetProperty("bars").EnumerateArray().ToList();
        Assert.Equal(2, bars.Count);
        Assert.Equal((75L, 375L, -300L, 26012m), (bars[0].GetProperty("buy").GetInt64(), bars[0].GetProperty("sell").GetInt64(),
            bars[0].GetProperty("delta").GetInt64(), bars[0].GetProperty("poc").GetDecimal()));
        Assert.Equal((26012.1m, 26012.1m, 26012m, 26012m), (bars[0].GetProperty("open").GetDecimal(), bars[0].GetProperty("high").GetDecimal(),
            bars[0].GetProperty("low").GetDecimal(), bars[0].GetProperty("close").GetDecimal()));
        var level = Assert.Single(bars[0].GetProperty("levels").EnumerateArray());
        Assert.Equal((26012m, 75L, 375L, 0L), (level.GetProperty("price").GetDecimal(), level.GetProperty("buy").GetInt64(),
            level.GetProperty("sell").GetInt64(), level.GetProperty("unknown").GetInt64()));

        var totals = json.GetProperty("totals");
        Assert.Equal((525L, 1_000L, 1_525L, 1_525L), (totals.GetProperty("placed").GetInt64(), totals.GetProperty("unplaced").GetInt64(),
            totals.GetProperty("volume").GetInt64(), totals.GetProperty("dayVolume").GetInt64()));
        Assert.Equal((375L, 0.7143), (totals.GetProperty("mergedVolume").GetInt64(), totals.GetProperty("mergedShare").GetDouble()));
        Assert.Equal(0.1m, json.GetProperty("tick").GetDecimal());
        Assert.False(json.GetProperty("recorder").GetProperty("recordingNow").GetBoolean());
    }

    [Fact]
    public async Task A_window_and_a_day_with_nothing_recorded_answer_too()
    {
        await using var db = Db();
        await new DhanTradesStore(db).StoreAsync(new DhanTradesBatch(Monday, "NSE:NIFTY26DECFUT", "NSE_FNO", 58875,
        [
            Row("snapshot", 1, Ist(9, 0), 0),
            Row("trade", 2, Ist(9, 15, 1), 75, 75, 2601210, 2601200, 2601210),
            Row("trade", 3, Ist(9, 21), 150, 75, 2601350, 2601300, 2601350),
        ]));

        var window = Json(await Footprint(db, from: new DateTimeOffset(Ist(9, 20)), to: new DateTimeOffset(Ist(9, 25)), barMinutes: 1));
        Assert.Equal("2026-12-07", window.GetProperty("session").GetString());
        var bar = Assert.Single(window.GetProperty("bars").EnumerateArray());
        Assert.Equal(Ist(9, 21), bar.GetProperty("startUtc").GetDateTime());
        Assert.Equal(0.5m, window.GetProperty("step").GetDecimal());

        var empty = Json(await Footprint(db, date: Christmas));
        Assert.Empty(empty.GetProperty("bars").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("securityId").ValueKind);
        Assert.Equal(0, empty.GetProperty("totals").GetProperty("placed").GetInt64());
        Assert.Equal(["2026-12-07"], empty.GetProperty("sessions").EnumerateArray().Select(d => d.GetString()));
    }

    [Theory]
    [InlineData(2, null, false)]          // a bar size not offered
    [InlineData(5, "0.001", false)]       // a part of a paisa
    [InlineData(5, "0", false)]
    [InlineData(5, "101", false)]
    [InlineData(5, "0.05", true)]
    [InlineData(15, "5", true)]
    public async Task Bar_sizes_and_steps_are_checked(int barMinutes, string? step, bool ok)
    {
        await using var db = Db();
        var result = await Footprint(db, date: Monday, barMinutes: barMinutes, step: step is null ? null : decimal.Parse(step, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(ok, result is OkObjectResult);
        if (!ok) Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task A_date_and_a_window_together_or_a_window_across_days_are_refused()
    {
        await using var db = Db();
        Assert.IsType<BadRequestObjectResult>(await Footprint(db, date: Monday, from: new DateTimeOffset(Ist(9, 20))));
        Assert.IsType<BadRequestObjectResult>(await Footprint(db, from: new DateTimeOffset(Ist(9, 20)), to: new DateTimeOffset(Ist(9, 20))));
        Assert.IsType<BadRequestObjectResult>(await Footprint(db, from: new DateTimeOffset(Ist(15, 0)), to: new DateTimeOffset(Ist(9, 20, day: Monday.AddDays(1)))));
    }
}
