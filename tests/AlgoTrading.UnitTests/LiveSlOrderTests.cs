using AlgoTrading.Api.Services.LiveTrading;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The SL order at the broker: there after every entry, gone before every
/// exit, and never a second sale of the same units.
/// </summary>
public sealed partial class LiveTradingTests
{
    [Fact]
    public async Task Every_entry_gets_its_sl_order_far_under_it()
    {
        using var desk = await HoldingAsync(lots: 2);

        var sl = Assert.Single(desk.Live.Sls);
        Assert.Equal((Call, "SELL", 2 * LotSize, 60m, 48m), (sl.Symbol, sl.Side, sl.Quantity, sl.Trigger, sl.Limit));
        var held = Assert.Single(desk.Positions());
        Assert.Equal((sl.Tag, "SL1", 60m, 48m, 2 * LotSize), (held.SlTag, held.SlOrderId, held.SlTrigger, held.SlLimit, held.SlQuantity));
        Assert.Single(desk.Lines(), x => x.Kind == "SL" && x.Tag == sl.Tag && x.Message.StartsWith("SL order at Upstox: SELL 130 units"));

        await desk.LookAsync();                                  // it is well: nothing is done
        Assert.Equal(["BUY", "sl"], desk.Live.Steps);
        Assert.Empty(desk.Alerts);
    }

    [Theory]
    [InlineData(120, 50, 20, 60, 48)]
    [InlineData(33.35, 50, 20, 16.65, 13.3)]
    [InlineData(0.2, 50, 20, 0.1, 0.05)]                         // the limit is at least a tick under
    [InlineData(100, 200, 90, 5, 3)]                             // held to 95% and 40%
    public void The_sl_levels_are_on_the_tick(double entry, double percent, double gap, double trigger, double limit) =>
        Assert.Equal(((decimal)trigger, (decimal)limit), LivePricing.Sl((decimal)entry, (decimal)percent, (decimal)gap, 0.05m));

    [Fact]
    public void A_premium_of_a_tick_has_no_room_for_one() => Assert.Null(LivePricing.Sl(0.05m, 50m, 20m, 0.05m));

    [Fact]
    public async Task An_exit_takes_the_sl_order_off_before_it_sells()
    {
        using var desk = await HoldingAsync();
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        Assert.Equal(["BUY", "sl", "sl cancel", "SELL"], desk.Live.Steps);
        var closed = Assert.Single(desk.Positions());
        Assert.Equal(("Closed", null, null), (closed.Status, closed.SlTag, closed.SlQuantity));
        Assert.Empty(desk.Alerts);
    }

    [Fact]
    public async Task While_the_sl_order_may_still_be_open_nothing_is_sold_and_it_is_cancelled_again()
    {
        using var desk = await HoldingAsync();
        desk.Live.SlCancelFails = true;
        await desk.Router.ProcessAsync(desk.Sell(reason: "target"), CancellationToken.None);
        desk.Advance(TimeSpan.FromSeconds(11));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.SweepAsync();

        Assert.DoesNotContain("SELL", desk.Live.Steps);
        Assert.Single(desk.Alerts, a => a.Message.StartsWith("The exit waits: the SL order at Upstox could not be cancelled"));
        Assert.NotNull(Assert.Single(desk.Positions()).SlTag);
        Assert.Null(desk.RouteRow().HaltReason);                 // nothing for the owner to clear

        desk.Live.SlCancelFails = false;
        desk.Live.Script(Fill());
        desk.Advance(TimeSpan.FromSeconds(11));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.SweepAsync();
        Assert.Equal(("Closed", "target"), (desk.Positions()[0].Status, desk.Positions()[0].ExitReason));
        Assert.Single(desk.Live.Steps, "SELL");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_sl_order_sold_before_its_cancel_is_not_sold_again(bool part)
    {
        using var desk = await HoldingAsync(lots: 2);
        desk.Live.Sl = new VenueState(part ? LotSize : 2 * LotSize, 58m, !part, false, part ? "open" : "complete");
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        var closed = Assert.Single(desk.Positions());
        Assert.Equal(("Closed", 2 * LotSize, null), (closed.Status, closed.SoldQuantity, closed.SlTag));
        Assert.Equal(part ? (58m + 119.9m) / 2 : 58m, closed.ExitPrice);
        Assert.Equal(part ? [2 * LotSize, LotSize] : [2 * LotSize], desk.Live.Quantities);
        Assert.Single(desk.Alerts, a => a.Title.Contains("the SL order sold"));
    }

    [Fact]
    public async Task An_sl_order_that_sold_is_booked_at_the_next_look_and_paper_goes_on()
    {
        using var desk = await HoldingAsync();
        desk.Live.Sl = new VenueState(LotSize, 58.4m, true, false, "complete");
        desk.Broker.Net[Call] = 0m;
        for (int i = 0; i < 3; i++)
        {
            await desk.Clock.TickAsync(CancellationToken.None);
            await desk.Router.DrainAsync(TimeSpan.FromSeconds(10));
            desk.Advance(TimeSpan.FromSeconds(15));
        }

        var closed = Assert.Single(desk.Positions());
        Assert.Equal(("Closed", 58.4m, "SL order at the broker (trigger ₹60.00)", null), (closed.Status, closed.ExitPrice, closed.ExitReason, closed.SlTag));
        Assert.Equal((58.4m - 120m) * LotSize, closed.GrossPnl);
        Assert.Null(desk.RouteRow().HaltReason);                 // the match did not take it for a difference

        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.DoesNotContain("SELL", desk.Live.Steps);
        Assert.Contains(desk.Lines(), x => x.Message.Contains("The live position was already closed"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public async Task A_triggered_sl_order_that_does_not_fill_is_taken_over_at_the_bid(int filled)
    {
        using var desk = await HoldingAsync(lots: 2);
        desk.Live.Sl = new VenueState(filled, filled > 0 ? 48m : null, false, false, "open", Triggered: true);
        if (filled == 0)
        {
            await desk.LookAsync();
            Assert.DoesNotContain("SELL", desk.Live.Steps);     // "open" with the price far above: left alone
        }

        desk.Market.Quote(Call, 40m, 39.5m, 40m);
        desk.Broker.Net[Call] = 2 * LotSize - filled;
        desk.Live.Script(Fill());
        await desk.LookAsync();

        var closed = Assert.Single(desk.Positions());
        Assert.Equal(("Closed", 2 * LotSize), (closed.Status, closed.SoldQuantity));
        Assert.Equal(["BUY", "sl", "sl cancel", "SELL"], desk.Live.Steps);
        Assert.Equal(2 * LotSize - filled, desk.Live.Quantities[^1]);
        Assert.Contains(desk.Alerts, a => a.Message.Contains("was triggered and did not fill"));
    }

    [Fact]
    public async Task A_restart_keeps_the_sl_order_and_the_next_exit_still_takes_it_off()
    {
        using var desk = await HoldingAsync();
        string tag = desk.Positions()[0].SlTag!;
        await desk.Clock.TickAsync(CancellationToken.None);
        Assert.Equal([tag], desk.Broker.Kept);

        desk.Restart();
        await desk.LookAsync();
        Assert.Single(desk.Live.Sls);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.Equal(["BUY", "sl", "sl cancel", "SELL"], desk.Live.Steps);
    }

    [Fact]
    public async Task A_refused_sl_order_is_said_and_tried_again_a_few_times()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, 1);
        desk.Market.PaperLots = 2;
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        desk.Live.RefuseSl = "Upstox refused the order (400: price out of range).";
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);
        desk.Broker.Net[Call] = LotSize;

        Assert.Equal("Open", Assert.Single(desk.Positions()).Status);
        Assert.Null(desk.Positions()[0].SlTag);
        Assert.Single(desk.Alerts, a => a.Message.Contains("price out of range") && a.Message.Contains("nothing sells it if the desk is down"));
        await desk.LookAsync();
        Assert.Single(desk.Live.Steps, "sl");                    // not at once

        for (int i = 0; i < 60; i++)
        {
            desk.Advance(TimeSpan.FromMinutes(1));
            desk.Market.Quote(Call, 120m, 119.9m, 120m);
            await desk.LookAsync();
        }

        Assert.Equal(5, desk.Live.Steps.Count(x => x == "sl"));
        Assert.Contains("It is not tried again.", desk.Alerts[^1].Message);
        Assert.Equal(4, desk.Lines().Count(x => x.Message.Contains("Tried again in")));
    }

    [Fact]
    public async Task An_sl_order_with_no_answer_is_looked_for_and_placed_again_only_when_upstox_never_had_it()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, 1);
        desk.Market.PaperLots = 2;
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        desk.Live.SlUnknown = true;
        desk.Live.Sl = new VenueState(0, null, false, false, "not found yet", Found: false);
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);
        desk.Broker.Net[Call] = LotSize;
        Assert.NotNull(desk.Positions()[0].SlTag);               // noted before it was sent
        Assert.Null(desk.RouteRow().HaltReason);

        // No exit goes beside it while it may still turn up.
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.DoesNotContain("SELL", desk.Live.Steps);

        desk.Advance(TimeSpan.FromSeconds(61));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.SweepAsync();
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    [Fact]
    public async Task Units_closed_by_hand_at_upstox_take_their_sl_order_with_them()
    {
        using var desk = await HoldingAsync();
        desk.Broker.Net[Call] = 0m;
        await desk.LookAsync();
        Assert.DoesNotContain("sl cancel", desk.Live.Steps);     // one look can be a late answer
        await desk.LookAsync();
        Assert.Contains("sl cancel", desk.Live.Steps);
        Assert.Null(desk.Positions()[0].SlTag);
        Assert.Single(desk.Alerts, a => a.Message.Contains("it could have opened a short"));

        await desk.Clock.ReconcileAsync(CancellationToken.None); // and the match still sees the difference
        await desk.Clock.ReconcileAsync(CancellationToken.None);
        Assert.Contains("disagree", desk.RouteRow().HaltReason);
    }

    [Fact]
    public async Task An_sl_order_that_cannot_be_read_is_looked_at_again_and_alarms_nobody()
    {
        using var desk = await HoldingAsync();
        desk.Live.SlReadFails = true;
        await desk.LookAsync();
        Assert.Empty(desk.Alerts);
        Assert.NotNull(desk.Positions()[0].SlTag);

        desk.Live.SlReadFails = false;
        desk.Live.Sl = new VenueState(LotSize, 58m, true, false, "complete");
        await desk.LookAsync();
        Assert.Equal("Closed", desk.Positions()[0].Status);
    }

    [Fact]
    public async Task Clearing_the_stop_leaves_no_sl_order_behind()
    {
        using var desk = await HoldingAsync();
        desk.Live.SlCancelFails = true;                          // an exit was asked for and waits
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        desk.Live.SlCancelFails = false;
        desk.Halt("broker and desk disagree: closed by hand");
        desk.Broker.Net[Call] = 0m;
        Assert.True(await desk.ClearAsync());
        Assert.Equal(["BUY", "sl", "sl cancel", "sl cancel"], desk.Live.Steps);
        Assert.Equal(("Closed", null), (desk.Positions()[0].Status, desk.Positions()[0].SlTag));
    }

    [Fact]
    public async Task A_part_close_leaves_an_sl_order_for_the_rest()
    {
        using var desk = await HoldingAsync(lots: 2);
        desk.Market.PaperLots = 1;
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(closed: false, paperLots: 1), CancellationToken.None);

        Assert.Equal(["BUY", "sl", "sl cancel", "SELL", "sl"], desk.Live.Steps);
        Assert.Equal((LotSize, LotSize), (desk.Positions()[0].Quantity, desk.Live.Sls[^1].Quantity));
    }

    [Fact]
    public async Task An_exit_that_must_wait_is_covered_again_meanwhile()
    {
        using var desk = await HoldingAsync();
        desk.Live.RefuseNext = "Upstox refused the order.";
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.Equal(["BUY", "sl", "sl cancel", "SELL", "sl"], desk.Live.Steps);
    }

    [Fact]
    public async Task Shadow_says_where_the_sl_order_would_be_and_that_it_would_have_sold()
    {
        using var desk = await HoldingAsync(LiveRouteModes.Shadow);
        Assert.Single(desk.Lines(), x => x.Kind == "SL" && x.Message.StartsWith("Would place an SL order: SELL 65 units"));
        await desk.LookAsync();
        Assert.Equal("Open", desk.Positions()[0].Status);

        desk.Market.Quote(Call, 59m, 58.5m, 59m);
        await desk.LookAsync();
        Assert.Equal(("Closed", 58.5m), (desk.Positions()[0].Status, desk.Positions()[0].ExitPrice));
        Assert.Contains(desk.Lines(), x => x.Message.StartsWith("The SL order would have sold 65 units"));
        Assert.Empty(desk.Live.Steps);                           // nothing was sent anywhere
    }

    [Fact]
    public async Task Switched_off_no_sl_order_is_placed()
    {
        using var desk = new LiveDesk();
        desk.Services.GetRequiredService<IOptionsMonitor<LiveTradingOptions>>().CurrentValue.BrokerSl = false;
        desk.Route(LiveRouteModes.Live, 1);
        desk.Market.PaperLots = 2;
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);
        desk.Broker.Net[Call] = LotSize;
        await desk.LookAsync();
        Assert.Equal(["BUY"], desk.Live.Steps);
    }

    [Fact]
    public void The_migrations_and_the_model_agree()
    {
        using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql("Host=nowhere").Options);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    // ------------------------------------------------------------------ any order of events

    /// <summary>
    /// A broker that fills by price: the premium moves between any two calls,
    /// so an SL order can go off while it is read, cancelled or replaced.
    /// </summary>
    private sealed class PriceBroker(Random random, FakeMarket market, FakeBroker account) : ILiveVenue
    {
        private sealed class Order(VenueOrder o)
        {
            public VenueOrder Is { get; } = o;
            public bool Triggered = o.Trigger is null, Final;
            public int Filled;
            public decimal Value;
        }

        private readonly Dictionary<string, Order> _orders = [];
        private int _tags;

        public decimal Bid { get; private set; } = 120m;
        public int Net { get; private set; }
        public int SlSold { get; private set; }
        public string? Broken { get; private set; }
        public bool Calm { get; set; }
        public string Mode => "LIVE";
        public IEnumerable<string> OpenSells => _orders.Values.Where(o => !o.Final && o.Is.Side == "SELL").Select(o => o.Is.Tag);

        public void Move()
        {
            if (!Calm) Bid = Math.Max(1m, LivePricing.Down(Bid * (decimal)(0.75 + 0.45 * random.NextDouble()), 0.05m));
            market.Quote(Call, Bid + 0.05m, Bid, Bid + 0.1m);
            foreach (var o in _orders.Values.Where(o => !o.Final))
            {
                if (!o.Triggered && Bid <= o.Is.Trigger) o.Triggered = true;
                bool sell = o.Is.Side == "SELL";
                if (!o.Triggered || (sell ? Bid < o.Is.Limit : Bid + 0.1m > o.Is.Limit)) continue;
                int left = o.Is.Quantity - o.Filled;
                int got = !Calm && left > LotSize && random.Next(3) == 0 ? LotSize : left;
                o.Filled += got;
                o.Value += got * Bid;
                o.Final = o.Filled == o.Is.Quantity;
                Net += sell ? -got : got;
                if (o.Is.Trigger is not null) SlSold += got;
                if (Net < 0) Broken ??= $"short by {-Net} after {o.Is.Tag}";
            }

            account.Net[Call] = Net;
        }

        private VenueOrder Take(VenueOrder o)
        {
            int open = _orders.Values.Where(x => !x.Final && x.Is.Side == "SELL").Sum(x => x.Is.Quantity - x.Filled);
            if (o.Side == "SELL" && open + o.Quantity > Net) Broken ??= $"{o.Tag} sells {o.Quantity} beside {open} with {Net} held";
            _orders[o.Tag] = new Order(o);
            Move();
            return o with { OrderIds = [o.Tag] };
        }

        public Task<VenueOrder> PlaceAsync(string symbol, string side, int lots, int quantity, decimal limit, CancellationToken cancellationToken) =>
            Task.FromResult(Take(new VenueOrder($"o{++_tags}", [], symbol, side, quantity, limit)));

        public VenueOrder PrepareSl(string symbol, int quantity, decimal trigger, decimal limit) => new($"sl{++_tags}", [], symbol, "SELL", quantity, limit, trigger);

        public Task<VenueOrder> PlaceSlAsync(VenueOrder sl, int lots, CancellationToken cancellationToken)
        {
            int chance = Calm ? 99 : random.Next(12);
            if (chance == 0) throw new LiveOrderRefusedException("no", byDesk: false);
            if (chance == 1) throw new LiveOrderUnknownException("No answer; never taken.", sl.Tag);
            var taken = Take(sl);
            return chance == 2 ? throw new LiveOrderUnknownException("No answer; it was taken.", sl.Tag) : Task.FromResult(taken);
        }

        public Task<VenueState> ReadAsync(VenueOrder order, CancellationToken cancellationToken)
        {
            Move();
            if (!Calm && random.Next(10) == 0) throw new HttpRequestException("connection reset");
            return Task.FromResult(State(order));
        }

        public Task<VenueState> CancelAsync(VenueOrder order, CancellationToken cancellationToken)
        {
            Move();
            // Only an SL order's cancel fails here: the other kind stops the script until the owner looks.
            if (order.Trigger is not null && !Calm && random.Next(4) == 0) throw new HttpRequestException("connection reset");
            if (_orders.TryGetValue(order.Tag, out var o)) o.Final = true;
            return Task.FromResult(State(order));
        }

        private VenueState State(VenueOrder order) => !_orders.TryGetValue(order.Tag, out var o)
            ? new VenueState(0, null, false, false, "not found yet", Found: false)
            : new VenueState(o.Filled, o.Filled > 0 ? o.Value / o.Filled : null, o.Final, false, o.Final ? "final" : o.Triggered ? "open" : "trigger pending",
                Triggered: o.Triggered && !o.Final);
    }

    private const int Seeds = 60;

    [Fact]
    public async Task Whatever_happens_when_no_unit_is_sold_twice_and_the_desk_ends_with_what_the_broker_has()
    {
        int soldBySl = 0, stopped = 0;
        await Parallel.ForEachAsync(Enumerable.Range(1, Seeds), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (seed, _unused) =>
        {
            var random = new Random(seed);
            PriceBroker? broker = null;
            using var desk = new LiveDesk(venue: (market, account) => broker = new PriceBroker(random, market, account));
            desk.Route(LiveRouteModes.Live, 2);
            desk.Market.PaperLots = 2;
            _ = desk.Router;                                     // builds the venue
            broker!.Move();
            await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

            for (int step = 0; step < 14; step++)
            {
                desk.Advance(TimeSpan.FromSeconds(random.Next(5, 90)));
                broker.Move();
                switch (random.Next(9))
                {
                    case 0:
                        desk.Restart();
                        break;
                    case 1 when desk.Market.PaperLots == 2:
                        desk.Market.PaperLots = 1;
                        desk.Router.Enqueue(desk.Sell(closed: false, paperLots: 1));
                        break;
                    case 2 when desk.Market.PaperLots > 0:
                        desk.Market.PaperLots = 0;
                        desk.Router.Enqueue(desk.Sell());
                        break;
                    case 3:
                        desk.Market.KillSwitch = random.Next(3) == 0;
                        break;
                    case 4 when desk.Market.PaperLots > 0 && !desk.Market.KillSwitch:
                        desk.Router.Enqueue(desk.Buy());
                        break;
                }

                await desk.Router.DrainAsync(TimeSpan.FromSeconds(10));
                await desk.LookAsync();
                Assert.True(broker.Broken is null, $"seed {seed}, step {step}: {broker.Broken}");
            }

            // The line is good again and everything is closed.
            broker.Calm = true;
            desk.Market.KillSwitch = true;
            for (int i = 0; i < 12 && desk.Positions().Any(x => x.Status == "Open"); i++)
            {
                desk.Advance(TimeSpan.FromSeconds(61));
                broker.Move();
                await desk.LookAsync();
            }

            Assert.True(broker.Broken is null, $"seed {seed}: {broker.Broken}");
            Assert.True(desk.RouteRow().HaltReason is not null || (broker.Net == 0 && !broker.OpenSells.Any() && desk.Positions().All(x => x.Status == "Closed")),
                $"seed {seed}: the broker holds {broker.Net}, open sells [{string.Join(",", broker.OpenSells)}], desk {string.Join(",", desk.Positions().Select(x => $"{x.Status} {x.Quantity} {x.SlTag}"))}");
            Interlocked.Add(ref soldBySl, broker.SlSold);
            if (desk.RouteRow().HaltReason is not null) Interlocked.Increment(ref stopped);
        });

        Assert.True(soldBySl > Seeds / 5 * LotSize, $"only {soldBySl} units were sold by SL orders: the test did not reach what it is for");
        Assert.True(stopped < Seeds / 5, $"{stopped} of {Seeds} ended with the script stopped, where the end is not checked");
    }
}
