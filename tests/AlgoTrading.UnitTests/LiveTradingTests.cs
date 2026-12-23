using AlgoTrading.Api.Services.LiveTrading;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.Simulator;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Upstox;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// Upstox part 3, the owner's design of 22 Dec 2026: any script can be routed,
/// Shadow sends nothing, a limit at the touch, 10 s and three tries, no order
/// when something is wrong, exits always tried, 15:10 square-off, every step
/// logged, and the paper run untouched.
/// </summary>
public sealed partial class LiveTradingTests
{
    private const string Call = "NSE:NIFTY26D2325500CE";
    private const string Index = "NSE:NIFTY50-INDEX";
    private const long Owner = 1;
    private const string Opener = "TrendRider";
    private const int LotSize = 65;

    private static readonly DateTime Morning = IstTime.FromIst(new DateTime(2026, 12, 23, 10, 0, 0));

    // ------------------------------------------------------------------ routing

    [Fact]
    public async Task A_script_not_switched_on_trades_on_paper_only()
    {
        using var desk = new LiveDesk();
        desk.Market.Quote(Call, 120m, 119.9m, 120.05m);

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Empty(desk.Lines());
        Assert.Equal(0, desk.Live.Placed);
        Assert.Empty(desk.Positions());
    }

    [Fact]
    public async Task Shadow_works_the_order_and_logs_it_without_sending_anything()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Shadow, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120.03m);
        desk.Broker.NotReady = "Upstox is not signed in today.";

        await desk.Router.ProcessAsync(desk.Buy(paperPrice: 120.05m), CancellationToken.None);

        var kinds = desk.Lines().Select(x => x.Kind).ToList();
        Assert.Equal(new[] { "Signal", "Problem", "Attempt", "OrderSent", "Fill", "SL" }, kinds);
        Assert.All(desk.Lines(), x => Assert.Equal("SHADOW", x.Mode));
        Assert.Contains("In live this order would stop here", desk.Lines()[1].Message);
        Assert.Contains("not sent: shadow", desk.Lines()[3].Message);
        Assert.Equal(0, desk.Live.Placed);                       // nothing reached the broker

        Assert.Equal(25_400m, desk.Lines()[0].IndexPrice);      // the index at the signal, for the log
        var attempt = desk.Lines()[2];
        Assert.Equal(120.05m, attempt.Price);                    // the ask, on the 0.05 tick, rounded up
        Assert.Equal(120.03m, attempt.Ask);

        var position = Assert.Single(desk.Positions());
        Assert.Equal("SHADOW", position.Mode);
        Assert.Equal(LotSize, position.Quantity);
        Assert.Equal(120.05m, position.EntryPrice);
        Assert.Equal(120.05m, position.PaperEntryPrice);
    }

    [Fact]
    public async Task A_shadow_exit_closes_the_trade_with_its_pnl_after_charges_and_its_slippage()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Shadow, lots: 2);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.Router.ProcessAsync(desk.Buy(paperPrice: 120m), CancellationToken.None);

        desk.Market.Quote(Call, 150m, 149.5m, 150.5m);
        await desk.Router.ProcessAsync(desk.Sell(paperPrice: 150m, reason: "index trail"), CancellationToken.None);

        var position = Assert.Single(desk.Positions());
        Assert.Equal("Closed", position.Status);
        Assert.Equal(149.5m, position.ExitPrice);                // the bid
        Assert.Equal((149.5m - 120m) * 130, position.GrossPnl);
        Assert.True(position.Charges > 0);
        Assert.Equal(position.GrossPnl - position.Charges, position.NetPnl);
        Assert.Equal("index trail", position.ExitReason);

        var closed = desk.Lines().Single(x => x.Kind == "TradeClosed");
        Assert.Equal(position.NetPnl, closed.Pnl);
        Assert.Contains("slippage", closed.Message);
        Assert.Contains("\"slippage\":-65", closed.DataJson);    // half a rupee on 130 units, against paper's 150
    }

    [Fact]
    public async Task Several_scripts_can_be_routed_at_once_each_with_its_own_lots()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Shadow, lots: 1);
        desk.Route(LiveRouteModes.Shadow, lots: 3, strategy: "TrendRiderV2");
        desk.Market.Quote(Call, 120m, 119.9m, 120m);

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);
        await desk.Router.ProcessAsync(desk.Buy(strategy: "TrendRiderV2", runId: 12), CancellationToken.None);

        Assert.Equal(new[] { 65, 195 }, desk.Positions().OrderBy(x => x.Id).Select(x => x.Quantity));
    }

    // ------------------------------------------------------------------ the loop

    [Fact]
    public async Task An_entry_not_filled_in_three_tries_is_cancelled_each_time_and_logged_as_missed()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Rest(), Rest(), Rest());

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Equal(3, desk.Live.Placed);
        Assert.Equal(3, desk.Live.Cancelled);
        Assert.Equal(3, desk.Lines().Count(x => x.Kind == "Attempt"));
        var miss = desk.Lines().Single(x => x.Kind == "Miss");
        Assert.Contains("Trade missed", miss.Message);
        Assert.Empty(desk.Positions());
        Assert.Empty(desk.Alerts);                               // a missed entry holds nothing: a line, no alarm
    }

    [Fact]
    public async Task A_missed_exit_says_what_is_still_held_and_alerts()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        desk.Live.Script(Rest(), Rest(), Rest());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        var miss = desk.Lines().Single(x => x.Kind == "Miss");
        Assert.Equal("error", miss.Severity);
        Assert.Contains("EXIT MISSED", miss.Message);
        Assert.Contains("65 units", miss.Message);
        Assert.Single(desk.Alerts, a => a.Title.Contains("exit missed"));
        Assert.Equal("Open", Assert.Single(desk.Positions()).Status);
    }

    [Fact]
    public async Task A_part_filled_entry_keeps_what_filled_and_tries_no_more()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 2);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Part(65));

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Equal(1, desk.Live.Placed);
        Assert.Equal(65, Assert.Single(desk.Positions()).Quantity);
        Assert.Contains(desk.Lines(), x => x.Kind == "Cancel" && x.Message.Contains("65 units kept"));
    }

    [Fact]
    public async Task A_part_filled_exit_keeps_selling_the_rest()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 2);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        desk.Live.Script(Part(65), Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        Assert.Equal(new[] { 130, 65 }, desk.Live.Quantities.Skip(1));   // the second try is for the rest
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    [Fact]
    public async Task A_refused_order_is_never_sent_again_and_alerts()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.RefuseNext = "UDAPI1154 The call came from an IP the Upstox app does not have as its static IP.";

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Equal(1, desk.Live.Attempts);
        Assert.Contains(desk.Lines(), x => x.Kind == "Reject" && x.Message.Contains("not sent again"));
        Assert.Single(desk.Alerts, a => a.Title.Contains("refused"));
    }

    [Fact]
    public async Task An_order_whose_outcome_is_unknown_stops_the_script_but_its_exit_still_goes()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        desk.Market.Quote("NSE:NIFTY26D2325600CE", 80m, 79.9m, 80m);
        desk.Live.UnknownNext = true;
        await desk.Router.ProcessAsync(desk.Buy(runId: 11, symbol: "NSE:NIFTY26D2325600CE"), CancellationToken.None);
        Assert.NotNull(desk.RouteRow().HaltReason);

        int placed = desk.Live.Placed;
        await desk.Router.ProcessAsync(desk.Buy(runId: 11, symbol: "NSE:NIFTY26D2325600CE"), CancellationToken.None);
        Assert.Equal(placed, desk.Live.Placed);                  // stopped: no new entry
        Assert.Contains(desk.Lines(), x => x.Kind == "Problem" && x.Message.Contains("This script is stopped"));

        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.Equal("Closed", desk.Positions().Single(x => x.Symbol == Call).Status);
    }

    [Fact]
    public async Task A_cancel_that_fails_stops_the_script_alerts_and_keeps_what_filled()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 2);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Part(65), Fill());
        desk.Live.CancelFails = true;

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Equal(1, desk.Live.Placed);                        // the order may still be open: no second try
        Assert.Contains("cancel could not be confirmed", desk.RouteRow().HaltReason);
        Assert.Contains(desk.Lines(), x => x.Kind == "Error" && x.Message.Contains("65 of 130 units are known to have filled"));
        Assert.Single(desk.Alerts, a => a.Title.Contains("cancel not confirmed") && a.Message.Contains("may still be open"));
        var held = Assert.Single(desk.Positions());               // so the exit finds it
        Assert.Equal((65, "Open"), (held.Quantity, held.Status));
    }

    [Theory]
    [InlineData(LiveRouteModes.Live, true)]
    [InlineData(LiveRouteModes.Shadow, false)]
    public async Task A_failure_no_rule_expects_is_alerted_and_stops_a_live_script(string mode, bool stopped)
    {
        using var desk = new LiveDesk();
        desk.Route(mode, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Market.LotSizeFails = true;

        desk.Router.Enqueue(desk.Buy());
        await desk.Router.DrainAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, desk.Router.Pending);
        Assert.Equal(stopped, desk.RouteRow().HaltReason is not null);
        Assert.Contains(desk.Lines(), x => x.Kind == "Error" && x.Mode == (stopped ? "LIVE" : "SHADOW") && x.Message.Contains("The router failed"));
        Assert.Single(desk.Alerts, a => a.Title.Contains("the desk failed on an order"));
    }

    // ------------------------------------------------------------------ an exit is owed until it is closed

    /// <summary>A live desk holding one bought lot of the call, which Upstox shows too.</summary>
    private static async Task<LiveDesk> HoldingAsync(string mode = LiveRouteModes.Live, int lots = 1)
    {
        var desk = new LiveDesk();
        desk.Route(mode, lots);
        desk.Market.PaperLots = 2;
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);
        desk.Broker.Net[Call] = lots * LotSize;
        return desk;
    }

    [Fact]
    public async Task A_missed_exit_goes_again_round_after_round_until_it_is_closed()
    {
        using var desk = await HoldingAsync();
        desk.Live.Script(Rest(), Rest(), Rest(), Rest(), Rest(), Rest(), Fill());
        await desk.Router.ProcessAsync(desk.Sell(150m, reason: "target"), CancellationToken.None);
        Assert.Equal(4, desk.Live.Placed);                       // the entry and three tries

        Assert.Equal(1, await desk.SweepAsync());
        Assert.Equal(7, desk.Live.Placed);                       // three more, missed again
        Assert.Equal("Open", Assert.Single(desk.Positions()).Status);

        Assert.Equal(1, await desk.SweepAsync());
        var closed = Assert.Single(desk.Positions());
        Assert.Equal(("Closed", 0, "target", 150m), (closed.Status, closed.Quantity, closed.ExitReason, closed.PaperExitPrice));
        Assert.Single(desk.Alerts, a => a.Title.Contains("exit done") && a.Message.Contains("after 3 rounds"));

        Assert.Equal(0, await desk.SweepAsync());                // nothing is owed, nothing more is sold
        Assert.Equal(8, desk.Live.Placed);
        Assert.Null(desk.RouteRow().HaltReason);
    }

    [Theory]
    [InlineData(LiveRouteModes.Live)]
    [InlineData(LiveRouteModes.Shadow)]
    public async Task A_script_takes_no_new_entry_while_its_exit_is_owed_and_goes_on_by_itself_after(string mode)
    {
        const string other = "NSE:NIFTY26D2325600CE";
        using var desk = await HoldingAsync(mode);
        desk.Market.Quote(other, 80m, 79.9m, 80m);
        desk.Market.Quote(Call, 120m, 119.9m, 120m, age: TimeSpan.FromMinutes(1));   // the feed stopped: the exit cannot go
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        await desk.Router.ProcessAsync(desk.Buy(runId: 11, symbol: other), CancellationToken.None);
        Assert.Single(desk.Positions());                         // no second position beside the first
        Assert.Contains(desk.Lines(), x => x.Kind == "Problem" && x.Message.Contains($"the exit of {Call} is not finished"));

        desk.Advance(TimeSpan.FromSeconds(11));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Market.Quote(other, 80m, 79.9m, 80m);
        desk.Live.Script(Fill(), Fill());
        await desk.SweepAsync();
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);

        await desk.Router.ProcessAsync(desk.Buy(runId: 11, symbol: other), CancellationToken.None);
        Assert.Equal("Open", desk.Positions().Single(x => x.Symbol == other).Status);
    }

    [Fact]
    public async Task An_exit_that_cannot_be_sent_is_looked_at_every_ten_seconds_and_said_once()
    {
        using var desk = await HoldingAsync();
        desk.Broker.NotReady = "Upstox is not signed in today.";
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        for (int i = 0; i < 6; i++)
        {
            Assert.Equal(1, await desk.SweepAsync());
            desk.Advance(TimeSpan.FromSeconds(10));
            desk.Market.Quote(Call, 120m, 119.9m, 120m);
        }

        Assert.Equal(1, desk.Live.Attempts);                     // the entry only
        Assert.Single(desk.Lines(), x => x.Message.Contains("not signed in today") && x.Message.Contains("tries again until it is closed"));

        desk.Broker.NotReady = null;
        desk.Live.Script(Fill());
        await desk.SweepAsync();
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    [Fact]
    public async Task A_refused_exit_is_tried_again_but_not_at_once()
    {
        using var desk = await HoldingAsync();
        desk.Live.RefuseNext = "UDAPI100074 The price is outside the range allowed.";
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.Contains(desk.Lines(), x => x.Kind == "Reject" && x.Message.Contains("the desk tries again"));

        desk.Live.Script(Fill());
        await desk.SweepAsync();
        Assert.Equal(2, desk.Live.Attempts);                     // too soon

        desk.Advance(TimeSpan.FromSeconds(31));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.SweepAsync();
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task An_exit_in_doubt_is_not_sent_again_until_the_owner_clears_it(bool cancelFails, bool restart)
    {
        using var desk = await HoldingAsync();
        desk.Halt("LIVE: broker and desk disagree (something older)");   // an older stop must not hide the new one
        desk.Live.UnknownNext = !cancelFails;
        desk.Live.CancelFails = cancelFails;
        desk.Live.Script(Rest());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        desk.Live.CancelFails = false;
        int sent = desk.Live.Attempts;
        if (restart) desk.Restart();

        desk.Advance(TimeSpan.FromMinutes(5));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        Assert.Equal(1, await desk.SweepAsync());
        Assert.Equal(sent, desk.Live.Attempts);                  // it may still be at the exchange

        Assert.True(await desk.ClearAsync());
        desk.Live.Script(Fill());
        await desk.SweepAsync();
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    // ------------------------------------------------------------------ the kill switch reads the live record

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_kill_switch_sells_a_live_position_whose_paper_leg_is_still_open(bool restart)
    {
        using var desk = await HoldingAsync();
        if (restart) desk.Restart();
        Assert.Equal(0, await desk.SweepAsync());                // paper holds it, nothing is owed

        desk.Market.KillSwitch = true;
        desk.Live.Script(Rest(), Rest(), Rest(), Fill());
        Assert.Equal(1, await desk.SweepAsync());                // missed at three prices
        Assert.Equal("Open", Assert.Single(desk.Positions()).Status);
        await desk.SweepAsync();

        var closed = Assert.Single(desk.Positions());
        Assert.Equal(("Closed", 0, "kill switch"), (closed.Status, closed.Quantity, closed.ExitReason));
        Assert.Equal(0, await desk.SweepAsync());
        Assert.Equal(5, desk.Live.Placed);
    }

    [Fact]
    public async Task The_kill_switch_does_not_sell_past_a_sell_in_doubt()
    {
        using var desk = await HoldingAsync();
        desk.Live.UnknownNext = true;
        desk.Live.Script(Rest());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        int sent = desk.Live.Attempts;

        desk.Market.KillSwitch = true;
        await desk.SweepAsync();
        desk.Advance(TimeSpan.FromMinutes(5));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.SweepAsync();
        Assert.Equal(sent, desk.Live.Attempts);

        // A round queued before the doubt was written is held at the door too.
        var held = Assert.Single(desk.Positions());
        await desk.Router.ProcessAsync(desk.Sell() with { Origin = "retry", PositionId = held.Id, PaperLots = 0 }, CancellationToken.None);
        Assert.Equal(sent, desk.Live.Attempts);
    }

    [Fact]
    public async Task A_kill_switch_that_cannot_be_read_sells_nothing_and_keeps_no_owed_exit_waiting()
    {
        using var desk = await HoldingAsync();
        desk.Market.KillSwitchFails = true;
        Assert.Equal(0, await desk.SweepAsync());
        Assert.Equal(1, desk.Live.Placed);

        Assert.Equal(1, await desk.Router.AskExitsAsync(10, "Stopped by admin"));
        desk.Live.Script(Fill());
        Assert.Equal(1, await desk.SweepAsync());
        Assert.Equal(("Closed", "Stopped by admin"), (desk.Positions()[0].Status, desk.Positions()[0].ExitReason));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pulling_the_kill_switch_answers_with_what_the_live_record_shows(bool fills)
    {
        using var desk = await HoldingAsync();
        desk.Market.KillSwitch = true;
        if (fills) desk.Live.Script(Fill());
        else desk.Broker.NotReady = "Upstox is not signed in";

        using var scope = desk.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        (await db.SimulationRuns.SingleAsync()).Status = "Stopped";
        await db.SaveChangesAsync();
        using var runner = new RunnerDesk();
        var risk = System.Reflection.DispatchProxy.Create<IRiskManagementService, KillSwitchControlTests.DatabaseRisk>();
        ((KillSwitchControlTests.DatabaseRisk)(object)risk).Db = db;
        var control = new AlgoTrading.Api.Services.KillSwitchControl(risk, RecapClockTests.Inert<IPaperTradingService>.Create(), runner.RunControl(db), runner.Registry, db,
            desk.Services.GetRequiredService<LiveTradeLog>(), desk.Clock) { LiveWait = TimeSpan.FromSeconds(fills ? 20 : 2) };

        await desk.Clock.StartAsync(CancellationToken.None);
        try
        {
            var result = await control.ActivateAsync("admin", "test", CancellationToken.None);

            Assert.Equal(fills, result.Complete);
            Assert.Equal(fills ? "Closed" : "Open", Assert.Single(desk.Positions()).Status);
            Assert.Equal(fills, !desk.Lines().Any(x => x.Message.StartsWith("The kill switch is on and 1 real position(s) are still open")));
            if (!fills)
            {
                Assert.StartsWith($"{LotSize} units of {Call} (", Assert.Single(result.LivePositions));
                Assert.StartsWith("REAL POSITIONS OPEN at Upstox: ", result.Left);
            }
        }
        finally
        {
            await desk.Clock.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Paper_asking_for_the_rest_does_not_sell_past_a_sell_in_doubt()
    {
        using var desk = await HoldingAsync(lots: 2);
        desk.Market.PaperLots = 1;
        desk.Live.UnknownNext = true;
        await desk.Router.ProcessAsync(desk.Sell(closed: false, paperLots: 1), CancellationToken.None);
        int sent = desk.Live.Attempts;

        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.Equal(sent, desk.Live.Attempts);

        Assert.True(await desk.ClearAsync());
        desk.Advance(TimeSpan.FromSeconds(11));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.SweepAsync();
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);   // both parts, once
        Assert.Equal(130, desk.Live.Quantities[^1]);
    }

    [Fact]
    public async Task A_position_the_owner_closed_at_upstox_is_never_sold_again_and_leaves_the_record_when_cleared()
    {
        using var desk = await HoldingAsync();
        desk.Live.Script(Rest(), Rest(), Rest());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        int sent = desk.Live.Attempts;

        desk.Broker.Net[Call] = 0m;                              // closed by hand
        for (int i = 0; i < 3; i++)
        {
            Assert.Null(desk.RouteRow().HaltReason);
            await desk.SweepAsync();
            desk.Advance(TimeSpan.FromSeconds(11));
            desk.Market.Quote(Call, 120m, 119.9m, 120m);
        }

        Assert.Contains("no longer shows", desk.RouteRow().HaltReason);
        Assert.Single(desk.Alerts, a => a.Message.Contains("closed at Upstox by hand?"));
        await desk.SweepAsync();
        Assert.Equal(sent, desk.Live.Attempts);
        Assert.Equal("Open", Assert.Single(desk.Positions()).Status);   // the owner decides, not the desk

        Assert.True(await desk.ClearAsync());
        var position = Assert.Single(desk.Positions());
        Assert.Equal(("Closed", 0, "closed at Upstox, not by the desk"), (position.Status, position.Quantity, position.ExitReason));
        Assert.Null(position.NetPnl);
        Assert.Equal(0, await desk.SweepAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_is_sold_again_while_upstox_does_not_say_what_is_held(bool fails)
    {
        using var desk = await HoldingAsync();
        desk.Live.Script(Rest(), Rest(), Rest());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        int sent = desk.Live.Attempts;

        if (fails) desk.Broker.NetFails = true;
        else desk.Broker.Unnamed = Call;
        for (int i = 0; i < 4; i++)
        {
            await desk.SweepAsync();
            desk.Advance(TimeSpan.FromSeconds(11));
            desk.Market.Quote(Call, 120m, 119.9m, 120m);
        }

        Assert.Equal(sent, desk.Live.Attempts);
        Assert.Null(desk.RouteRow().HaltReason);                 // not read is not "none held"
        Assert.Contains(desk.Alerts, a => a.Message.Contains("nothing is sold blind"));

        desk.Broker.NetFails = false;
        desk.Broker.Unnamed = null;
        desk.Live.Script(Fill());
        await desk.SweepAsync();
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    [Theory]
    [InlineData(65, 0)]                                          // only the other script's lot is left there
    [InlineData(130, 1)]
    public async Task An_exit_tried_again_never_sells_another_scripts_lot(int atUpstox, int sold)
    {
        using var desk = await HoldingAsync();
        desk.Route(LiveRouteModes.Live, 1, "SpotRunnerV2");
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(strategy: "SpotRunnerV2", runId: 12), CancellationToken.None);

        desk.Live.Script(Rest(), Rest(), Rest());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        int placed = desk.Live.Placed;

        desk.Broker.Net[Call] = atUpstox;
        desk.Live.Script(Fill());
        await desk.SweepAsync();
        Assert.Equal(sold, desk.Live.Placed - placed);
        Assert.Equal("Open", desk.Positions().Single(x => x.StrategyName == "SpotRunnerV2").Status);
    }

    [Fact]
    public async Task A_restart_forgets_no_exit()
    {
        using var desk = await HoldingAsync();
        desk.Live.Script(Rest(), Rest(), Rest());
        await desk.Router.ProcessAsync(desk.Sell(reason: "index stop"), CancellationToken.None);

        desk.Restart();
        await desk.Router.ProcessAsync(desk.Buy(runId: 11), CancellationToken.None);
        Assert.Single(desk.Positions());                         // still no new entry

        desk.Live.Script(Fill());
        Assert.Equal(1, await desk.SweepAsync());
        var position = Assert.Single(desk.Positions());
        Assert.Equal(("Closed", "index stop", 150m), (position.Status, position.ExitReason, position.PaperExitPrice));
    }

    [Fact]
    public async Task An_exit_the_router_never_heard_of_is_found_when_paper_is_out()
    {
        using var desk = await HoldingAsync();
        Assert.Equal(0, await desk.SweepAsync());                // paper holds it too

        desk.Market.PaperLots = 0;                               // paper sold; the restart lost the signal
        desk.Live.Script(Fill());
        Assert.Equal(0, await desk.SweepAsync());                // believed at the second look
        Assert.Equal(1, await desk.SweepAsync());
        Assert.Equal(("Closed", "paper is out of it"), (desk.Positions().Single().Status, desk.Positions().Single().ExitReason));
    }

    [Fact]
    public async Task A_missed_part_close_goes_again_for_its_part_only()
    {
        using var desk = await HoldingAsync(lots: 2);
        desk.Market.PaperLots = 1;
        desk.Live.Script(Rest(), Rest(), Rest());
        await desk.Router.ProcessAsync(desk.Sell(closed: false, paperLots: 1), CancellationToken.None);

        desk.Live.Script(Fill());
        Assert.Equal(1, await desk.SweepAsync());
        var position = Assert.Single(desk.Positions());
        Assert.Equal((65, "Open", null), (position.Quantity, position.Status, position.ExitReason));
        Assert.Equal(0, await desk.SweepAsync());

        desk.Broker.Net[Call] = 65m;
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
        Assert.Equal(65, desk.Live.Quantities[^1]);
    }

    [Fact]
    public async Task A_failure_before_an_exit_is_sent_does_not_stop_it_going_again()
    {
        using var desk = await HoldingAsync();
        desk.Market.QuoteFails = true;
        desk.Router.Enqueue(desk.Sell());
        await desk.Router.DrainAsync(TimeSpan.FromSeconds(10));
        Assert.Single(desk.Alerts, a => a.Title.Contains("the desk failed on an order"));
        Assert.Null(desk.RouteRow().HaltReason);                 // nothing was out, so nothing is in doubt

        desk.Market.QuoteFails = false;
        desk.Advance(TimeSpan.FromSeconds(31));
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        Assert.Equal(1, await desk.SweepAsync());
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    [Fact]
    public async Task After_the_square_off_time_the_clock_goes_on_until_nothing_is_open()
    {
        using var desk = await HoldingAsync();
        desk.Advance(TimeSpan.FromHours(5) + TimeSpan.FromMinutes(11));     // 15:11 IST
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Broker.CancelOpenFails = true;                      // a restart's leftovers are not cleared yet

        desk.Live.Script(Rest(), Rest(), Rest(), Fill());
        await desk.Clock.TickAsync(CancellationToken.None);
        await desk.Router.DrainAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, desk.Live.Placed);                       // the square-off's own three tries, missed

        await desk.Clock.TickAsync(CancellationToken.None);
        await desk.Router.DrainAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, desk.Live.Placed);                       // an old order may still be open: wait for its cancel

        desk.Broker.CancelOpenFails = false;
        await desk.Clock.TickAsync(CancellationToken.None);
        await desk.Router.DrainAsync(TimeSpan.FromSeconds(10));
        var position = Assert.Single(desk.Positions());
        Assert.Equal("Closed", position.Status);
        Assert.StartsWith("square-off", position.ExitReason);
    }

    // ------------------------------------------------------------------ nothing blind

    [Fact]
    public async Task With_the_kill_switch_on_no_entry_goes_but_an_exit_does()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        desk.Market.KillSwitch = true;
        await desk.Router.ProcessAsync(desk.Buy(runId: 11), CancellationToken.None);
        Assert.Equal(1, desk.Live.Placed);
        Assert.Contains(desk.Lines(), x => x.Message.Contains("kill switch is on"));

        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.Equal(2, desk.Live.Placed);
    }

    [Fact]
    public async Task The_kill_switch_cancels_a_resting_entry_at_once_and_tries_no_more()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Rest(), Rest(), Rest());
        desk.Live.OnRead = () => desk.Market.KillSwitch = true;    // pulled while the order rests

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Equal(1, desk.Live.Placed);
        Assert.Equal(1, desk.Live.Cancelled);
        Assert.Contains(desk.Lines(), x => x.Kind == "Cancel" && x.Message.Contains("cancelled at once; nothing filled"));
        Assert.DoesNotContain(desk.Lines(), x => x.Kind == "Miss");
        Assert.Empty(desk.Positions());
    }

    [Fact]
    public async Task The_kill_switch_does_not_stop_an_exit_that_rests()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        desk.Market.KillSwitch = true;
        desk.Live.Script(Rest(), Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        Assert.Equal(3, desk.Live.Placed);                         // the exit tried again and sold
        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    [Fact]
    public async Task Pulling_and_releasing_the_kill_switch_are_owner_lines_in_the_log()
    {
        using var desk = new LiveDesk();
        var log = desk.Services.GetRequiredService<LiveTradeLog>();

        await log.KillSwitchAsync(true, "admin", " market crashed ");
        await log.KillSwitchAsync(false, "admin", null);

        var lines = desk.Lines();
        Assert.All(lines, x => Assert.Equal("OwnerAction", x.Kind));
        Assert.Equal("error", lines[0].Severity);
        Assert.StartsWith("Kill switch PULLED by admin (market crashed). No new live or shadow entry", lines[0].Message);
        Assert.Equal("Kill switch released by admin. Entries can go again once runs are started.", lines[1].Message);
    }

    [Fact]
    public async Task A_stale_quote_sends_no_order_and_alerts()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m, age: TimeSpan.FromSeconds(90));

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Equal(0, desk.Live.Placed);
        Assert.Contains(desk.Lines(), x => x.Kind == "Problem" && x.Message.Contains("90 s old"));
        Assert.NotEmpty(desk.Alerts);
    }

    [Fact]
    public async Task Live_without_a_sign_in_sends_nothing_and_alerts()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Broker.NotReady = "Upstox is not signed in today.";

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Equal(0, desk.Live.Placed);
        Assert.Contains(desk.Lines(), x => x.Kind == "Problem" && x.Message.Contains("not signed in"));
        Assert.NotEmpty(desk.Alerts);
    }

    [Fact]
    public async Task Too_little_margin_sends_no_buy()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Broker.Margin = 5_000m;                             // the buy needs 120 × 65 = 7,800

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Equal(0, desk.Live.Placed);
        Assert.Contains(desk.Lines(), x => x.Message.Contains("margin"));
    }

    [Fact]
    public async Task No_new_entry_after_the_square_off_time()
    {
        using var desk = new LiveDesk(IstTime.FromIst(new DateTime(2026, 12, 23, 15, 11, 0)));
        desk.Route(LiveRouteModes.Shadow, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);

        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        Assert.Empty(desk.Positions());
        Assert.Contains(desk.Lines(), x => x.Message.Contains("After 15:10 IST"));
    }

    [Fact]
    public async Task A_paper_sell_that_opens_a_short_is_never_sent()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Market.PaperLots = -2;

        await desk.Router.ProcessAsync(desk.Sell(closed: false), CancellationToken.None);

        Assert.Equal(0, desk.Live.Placed);
        Assert.Contains(desk.Lines(), x => x.Message.Contains("never sells options short"));
    }

    [Fact]
    public async Task A_part_close_on_paper_sells_the_same_share_live()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Shadow, lots: 2);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.Router.ProcessAsync(desk.Buy(paperLots: 2), CancellationToken.None);

        desk.Market.PaperLots = 1;                               // paper sold one of its two
        await desk.Router.ProcessAsync(desk.Sell(closed: false, paperLots: 1), CancellationToken.None);

        var position = Assert.Single(desk.Positions());
        Assert.Equal(65, position.Quantity);
        Assert.Equal("Open", position.Status);
    }

    [Fact]
    public async Task A_script_switched_off_still_closes_what_it_holds()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Shadow, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        desk.Route(LiveRouteModes.Off, lots: 1);
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        Assert.Equal("Closed", Assert.Single(desk.Positions()).Status);
    }

    // ------------------------------------------------------------------ the clock

    [Fact]
    public async Task The_square_off_closes_every_open_position()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Shadow, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        int closing = await desk.Clock.SquareOffAsync(DateOnly.FromDateTime(IstTime.ToIst(Morning)), CancellationToken.None);
        await desk.Router.DrainAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, closing);
        var position = Assert.Single(desk.Positions());
        Assert.Equal("Closed", position.Status);
        Assert.StartsWith("square-off", position.ExitReason);

        // Paper's own exit comes later: nothing is sent, and the log says why.
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        Assert.Contains("already closed (square-off at 15:10 IST", desk.Lines().Last().Message);
        Assert.Single(desk.Positions());
    }

    [Fact]
    public async Task The_day_ends_with_a_line_per_script()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Shadow, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        await desk.Clock.SummariseAsync(DateOnly.FromDateTime(IstTime.ToIst(Morning)), CancellationToken.None);

        var day = desk.Lines().Single(x => x.Kind == "DayEnd");
        Assert.Contains("Opener: day closed. 1 trade(s)", day.Message);
        Assert.Contains("2 order(s) sent, 2 fill(s), 0 miss(es), 0 problem line(s)", day.Message);   // shadow counts its would-be orders
        Assert.Equal("info", day.Severity);
        Assert.Equal(desk.Positions().Single().NetPnl, day.Pnl);

        // A restart after the day end does not write it again.
        await desk.Clock.SummariseAsync(DateOnly.FromDateTime(IstTime.ToIst(Morning)), CancellationToken.None);
        Assert.Single(desk.Lines(), x => x.Kind == "DayEnd");
    }

    [Fact]
    public async Task Broker_and_desk_disagreeing_stops_the_script_and_alerts()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        desk.Broker.Net[Call] = 0m;                              // Upstox shows nothing; the desk holds 65
        Assert.True(await desk.Clock.ReconcileAsync(CancellationToken.None));
        Assert.Null(desk.RouteRow().HaltReason);                 // one look is not enough
        Assert.False(await desk.Clock.ReconcileAsync(CancellationToken.None));

        Assert.Contains("disagree", desk.RouteRow().HaltReason);
        Assert.Contains(desk.Lines(), x => x.Kind == "Reconcile");
        Assert.Contains(desk.Alerts, a => a.Title.Contains("disagree"));

        desk.Broker.Net[Call] = 65m;
        Assert.True(await desk.Clock.ReconcileAsync(CancellationToken.None));
        Assert.Contains(desk.Lines(), x => x.Kind == "Reconcile" && x.Severity == "info" && x.Message.StartsWith("No longer so"));
    }

    private const string AtUpstox = "NIFTY 25500 CE 23 DEC 26";

    [Theory]
    [InlineData(LiveRouteModes.Live)]
    [InlineData(LiveRouteModes.Off)]                             // switched off after the order: still looked at
    public async Task A_position_the_desk_bought_and_has_no_record_of_is_found_with_an_empty_ledger(string now)
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, 1, "SpotRunnerV2");
        desk.Route(LiveRouteModes.Live, 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Live.UnknownNext = true;                            // no answer; it did fill
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);
        Assert.Empty(desk.Positions());
        await desk.ClearAsync();
        desk.Route(now, 1);
        if (now == LiveRouteModes.Off) desk.Route(LiveRouteModes.Off, 1, "SpotRunnerV2");

        desk.Broker.Others.Add(new BrokerContract(AtUpstox, 65m, 65m, ["ofno-0123456789ab"], null));
        await desk.Clock.ReconcileAsync(CancellationToken.None);
        Assert.False(await desk.Clock.ReconcileAsync(CancellationToken.None));

        Assert.Contains("no record here", desk.RouteRow().HaltReason);
        Assert.Null(desk.RouteRow("SpotRunnerV2").HaltReason);   // the tag in the log names the script
        Assert.Single(desk.Alerts, a => a.Title.Contains("disagree") && a.Message.Contains("close them at Upstox by hand"));
    }

    [Fact]
    public async Task A_lost_position_no_line_names_stops_every_live_script()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, 1);
        desk.Route(LiveRouteModes.Live, 1, "SpotRunnerV2");
        desk.Broker.Others.Add(new BrokerContract(AtUpstox, 65m, 65m, ["ofno-ffffffffffff"], null));

        await desk.Clock.ReconcileAsync(CancellationToken.None);
        Assert.False(await desk.Clock.ReconcileAsync(CancellationToken.None));
        Assert.NotNull(desk.RouteRow().HaltReason);
        Assert.NotNull(desk.RouteRow("SpotRunnerV2").HaltReason);
    }

    [Fact]
    public async Task What_the_owner_trades_by_hand_is_noted_once_and_stops_nothing()
    {
        using var desk = await HoldingAsync();
        desk.Broker.DeskNet[Call] = 65m;
        desk.Broker.Net[Call] = 130m;                            // one lot more in the desk's own contract
        desk.Broker.Others.Add(new BrokerContract("RELIANCE", 10m, 0m, [], null));
        desk.Broker.Others.Add(new BrokerContract("NIFTY 26000 CE 23 DEC 26", -65m, 0m, [], null));

        for (int i = 0; i < 4; i++) Assert.True(await desk.Clock.ReconcileAsync(CancellationToken.None));

        Assert.Null(desk.RouteRow().HaltReason);
        Assert.Empty(desk.Alerts);
        var lines = desk.Lines().Where(x => x.Kind == "Reconcile").ToList();
        Assert.Equal(3, lines.Count);
        Assert.All(lines, x => Assert.Equal("info", x.Severity));
        Assert.Contains(lines, x => x.Message.Contains($"{Call}: 65 units"));
    }

    [Fact]
    public async Task A_fill_that_is_not_in_the_ledger_yet_is_no_difference()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Live, 1);
        desk.Market.PaperLots = 2;
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        desk.Broker.Net[Call] = 65m;                             // Upstox shows it at once
        int looks = 0;
        desk.Live.OnRead = () =>
        {
            for (int i = 0; i < 2; i++, looks++)
                Assert.True(desk.Clock.ReconcileAsync(CancellationToken.None).GetAwaiter().GetResult());
        };
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        desk.Broker.Net[Call] = 0m;                              // and the sale too
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);

        Assert.True(looks >= 4);
        Assert.Null(desk.RouteRow().HaltReason);
        Assert.DoesNotContain(desk.Lines(), x => x.Kind == "Reconcile");
    }

    [Fact]
    public async Task A_difference_that_stays_is_said_again_but_the_owners_clear_holds()
    {
        using var desk = await HoldingAsync();
        desk.Broker.Net[Call] = 0m;
        await desk.Clock.ReconcileAsync(CancellationToken.None);
        await desk.Clock.ReconcileAsync(CancellationToken.None);
        Assert.True(await desk.ClearAsync());

        desk.Advance(TimeSpan.FromMinutes(5));
        Assert.False(await desk.Clock.ReconcileAsync(CancellationToken.None));
        Assert.Single(desk.Alerts, a => a.Title.Contains("disagree"));
        desk.Advance(TimeSpan.FromMinutes(5));
        Assert.False(await desk.Clock.ReconcileAsync(CancellationToken.None));
        Assert.Equal(2, desk.Alerts.Count(a => a.Title.Contains("disagree")));
        Assert.Null(desk.RouteRow().HaltReason);
    }

    [Fact]
    public async Task No_exit_goes_beside_a_desk_sell_still_open_at_upstox()
    {
        using var desk = await HoldingAsync();
        desk.Broker.Open[Call] = $"SELL {Call}, 65 units at ₹119.90, tag ofno-aaaaaaaaaaaa";
        await desk.Clock.ReconcileAsync(CancellationToken.None);
        Assert.False(await desk.Clock.ReconcileAsync(CancellationToken.None));
        Assert.Contains("no script is working it", desk.RouteRow().HaltReason);

        desk.Market.PaperLots = 0;
        int sent = desk.Live.Attempts;
        await desk.SweepAsync();
        Assert.Equal(1, await desk.SweepAsync());                // owed, and waiting
        Assert.Equal(sent, desk.Live.Attempts);
    }

    [Fact]
    public async Task An_account_that_cannot_be_read_with_a_position_open_is_said_after_five_minutes()
    {
        using var desk = await HoldingAsync();
        desk.Broker.NetFails = true;
        Assert.True(await desk.Clock.ReconcileAsync(CancellationToken.None));
        desk.Advance(TimeSpan.FromMinutes(4));
        await desk.Clock.ReconcileAsync(CancellationToken.None);
        Assert.Empty(desk.Alerts);

        desk.Advance(TimeSpan.FromMinutes(2));
        await desk.Clock.ReconcileAsync(CancellationToken.None);
        await desk.Clock.ReconcileAsync(CancellationToken.None);
        Assert.Single(desk.Alerts, a => a.Title.Contains("account not read") && a.Message.Contains("for 6 min"));
        Assert.Null(desk.RouteRow().HaltReason);
    }

    [Fact]
    public async Task The_clock_takes_its_second_look_at_the_next_tick()
    {
        using var desk = await HoldingAsync();
        desk.WithoutSl();                                        // with one, it is cancelled first: see LiveSlOrderTests
        desk.Broker.Net[Call] = 0m;
        await desk.Clock.TickAsync(CancellationToken.None);
        desk.Advance(TimeSpan.FromSeconds(15));
        await desk.Clock.TickAsync(CancellationToken.None);
        Assert.Contains("disagree", desk.RouteRow().HaltReason);
    }

    [Fact]
    public void The_account_is_put_together_from_positions_and_the_desks_own_orders()
    {
        static UpstoxPosition Held(string key, string name, decimal quantity) => new(key, name, "NFO", "I", quantity, null, null, null, null, null, null, null, null);
        static UpstoxOrder Order(string key, string name, string side, decimal quantity, decimal? filled, string status, string tag) =>
            new("1", "2", key, name, side, "LIMIT", "I", quantity, 120m, 120m, filled, null, status, string.Empty, tag, string.Empty);

        var contracts = UpstoxLiveAccount.Contracts(
            new Dictionary<string, string> { ["NSE_FO|1"] = Call, ["NSE_FO|9"] = "NSE:NIFTY26D2326000CE" },
            [Held("NSE_FO|1", "NIFTY 25500 CE", 130m), Held("NSE_FO|2", "NIFTY 25400 PE", 65m), Held("NSE_EQ|3", "RELIANCE", 10m), Held("NSE_EQ|4", "TCS", 0m)],
            [
                Order("NSE_FO|1", "NIFTY 25500 CE", "BUY", 130m, 130m, "complete", "ofno-1"),
                Order("NSE_FO|1", "NIFTY 25500 CE", "SELL", 65m, 0m, "open", "ofno-2"),
                Order("NSE_FO|1", "NIFTY 25500 CE", "SELL", 65m, 65m, "complete", ""),           // by hand
                Order("NSE_FO|2", "NIFTY 25400 PE", "BUY", 65m, null, "complete", "ofno-3"),
                Order("NSE_FO|2", "NIFTY 25400 PE", "BUY", 65m, 0m, "cancelled", "ofno-4"),
            ]).ToDictionary(c => c.Name);

        Assert.Equal(4, contracts.Count);                        // the one closed by hand today holds nothing and is not the desk's
        Assert.Equal((130m, 130m), (contracts[Call].Net, contracts[Call].DeskNet));
        Assert.Equal($"SELL {Call}, 65 units at ₹120.00, tag ofno-2", contracts[Call].OpenDeskOrder);
        Assert.Equal(["ofno-1", "ofno-2"], contracts[Call].DeskTags);
        Assert.Equal((65m, 65m, null), (contracts["NIFTY 25400 PE"].Net, contracts["NIFTY 25400 PE"].DeskNet, contracts["NIFTY 25400 PE"].OpenDeskOrder));
        Assert.Equal((10m, 0m), (contracts["RELIANCE"].Net, contracts["RELIANCE"].DeskNet));
        Assert.Equal((0m, 0m), (contracts["NSE:NIFTY26D2326000CE"].Net, contracts["NSE:NIFTY26D2326000CE"].DeskNet));

        // An SL order the ledger knows is open on purpose; any other open desk order is still named.
        var orders = new[] { Order("NSE_FO|1", "NIFTY 25500 CE", "SELL", 65m, 0m, "trigger pending", "ofno-sl") };
        var keys = new Dictionary<string, string> { ["NSE_FO|1"] = Call };
        Assert.Null(Assert.Single(UpstoxLiveAccount.Contracts(keys, [], orders, new HashSet<string> { "ofno-sl" })).OpenDeskOrder);
        Assert.Contains("ofno-sl", Assert.Single(UpstoxLiveAccount.Contracts(keys, [], orders)).OpenDeskOrder);
    }

    [Fact]
    public async Task A_live_script_without_a_sign_in_is_said_once_before_any_order()
    {
        using var desk = new LiveDesk();
        Assert.False(await desk.Clock.CheckSignInAsync(Morning, CancellationToken.None));   // nothing is Live yet: look again later

        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Broker.NotReady = "Upstox is not signed in today.";
        Assert.True(await desk.Clock.CheckSignInAsync(Morning, CancellationToken.None));

        var line = Assert.Single(desk.Lines());
        Assert.Equal("Problem", line.Kind);
        Assert.Contains("Opener is set to Live, but Upstox is not signed in today.", line.Message);
        Assert.Single(desk.Alerts, a => a.Title == "LIVE · Upstox not ready for live scripts");

        desk.Broker.NotReady = null;
        Assert.True(await desk.Clock.CheckSignInAsync(Morning, CancellationToken.None));     // ready: done for the day, no line
        Assert.Single(desk.Lines());
    }

    [Theory]
    [InlineData(8, 44, false)]
    [InlineData(8, 45, true)]
    [InlineData(9, 14, true)]
    public async Task A_missing_sign_in_is_said_from_0845_with_time_left_to_fix_it(int hour, int minute, bool said)
    {
        using var desk = new LiveDesk(IstTime.FromIst(new DateTime(2026, 12, 24, hour, minute, 0)));
        desk.Market.ClosedUntil = IstTime.FromIst(new DateTime(2026, 12, 24, 9, 15, 0));   // "closed" at 08:45 is not a holiday
        desk.Route(LiveRouteModes.Live, lots: 1);
        desk.Broker.NotReady = "Upstox is not signed in today.";
        await desk.Clock.TickAsync(CancellationToken.None);
        await desk.Clock.TickAsync(CancellationToken.None);      // once a day

        if (!said)
        {
            Assert.Empty(desk.Alerts);
            return;
        }

        var early = Assert.Single(desk.Alerts);
        Assert.Equal("LIVE · Upstox needs you before the open", early.Title);
        Assert.Contains("Opener is set to Live, but Upstox is not signed in today. Fix it before 09:15 IST", early.Message);

        // Nothing was done: the open says it again, as an error.
        desk.Advance(TimeSpan.FromMinutes(31));
        await desk.Clock.TickAsync(CancellationToken.None);
        Assert.Contains(desk.Alerts, a => a.Title == "LIVE · Upstox not ready for live scripts");
    }

    [Fact]
    public async Task No_reminder_on_a_holiday_without_a_live_script_or_when_upstox_is_ready()
    {
        var early = IstTime.FromIst(new DateTime(2026, 12, 25, 8, 50, 0));
        using (var holiday = new LiveDesk(early))
        {
            holiday.Market.ClosedUntil = early.AddDays(3);
            holiday.Route(LiveRouteModes.Live, lots: 1);
            holiday.Broker.NotReady = "Upstox is not signed in today.";
            await holiday.Clock.TickAsync(CancellationToken.None);
            Assert.Empty(holiday.Alerts);
        }

        using var desk = new LiveDesk(early);
        desk.Route(LiveRouteModes.Shadow, lots: 1);
        desk.Broker.NotReady = "Upstox is not signed in today.";
        await desk.Clock.TickAsync(CancellationToken.None);
        Assert.Empty(desk.Alerts);

        desk.Route(LiveRouteModes.Live, lots: 1);                // switched on at 08:50: looked at again
        desk.Broker.NotReady = null;
        await desk.Clock.TickAsync(CancellationToken.None);
        Assert.Empty(desk.Alerts);
    }

    // ------------------------------------------------------------------ the console

    [Fact]
    public async Task An_open_position_shows_what_it_stands_at_before_charges()
    {
        using var desk = await HoldingAsync(lots: 2);
        desk.Market.Quote(Call, 131.5m, 131m, 132m, TimeSpan.FromSeconds(40));
        await using var scope = desk.Services.CreateAsyncScope();
        var console = scope.ServiceProvider.GetRequiredService<LiveTradingDesk>();

        var open = Assert.Single((await console.OverviewAsync(CancellationToken.None)).Positions);
        Assert.Equal((131.5m, 11.5m * 2 * LotSize), (open.LastPrice, open.OpenPnl));
        Assert.Equal(40, open.LastPriceAgeSeconds!.Value, 1);

        // A part sold counts at its own price.
        desk.Market.PaperLots = 1;
        desk.Market.Quote(Call, 130m, 130m, 130.1m);
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(closed: false, paperLots: 1), CancellationToken.None);
        desk.Market.Quote(Call, 110m, 109.9m, 110m);
        var overview = await console.OverviewAsync(CancellationToken.None);
        Assert.Equal((130m - 120m) * LotSize + (110m - 120m) * LotSize, Assert.Single(overview.Positions).OpenPnl);

        // Closed: exit − entry, with the charges beside it and not in it.
        desk.Market.PaperLots = 0;
        desk.Live.Script(Fill());
        await desk.Router.ProcessAsync(desk.Sell(), CancellationToken.None);
        overview = await console.OverviewAsync(CancellationToken.None);
        var closed = Assert.Single(overview.Positions);
        Assert.Null(closed.OpenPnl);
        Assert.Equal((closed.ExitPrice - 120m) * 2 * LotSize, closed.GrossPnl);
        var total = Assert.Single(overview.Totals);
        Assert.Equal((closed.GrossPnl!.Value, closed.Charges!.Value, (decimal?)0m), (total.GrossPnl, total.Charges, total.OpenPnl));
        Assert.True(total.Charges > 0);
    }

    [Fact]
    public async Task Without_a_price_the_running_figure_is_not_known_rather_than_zero()
    {
        using var desk = await HoldingAsync();
        desk.Market.QuoteFails = true;
        desk.Market.KillSwitchFails = true;
        await using var scope = desk.Services.CreateAsyncScope();
        var console = scope.ServiceProvider.GetRequiredService<LiveTradingDesk>();

        var overview = await console.OverviewAsync(CancellationToken.None);   // and the page still opens, with "Close all" on it
        Assert.Null(Assert.Single(overview.Positions).OpenPnl);
        Assert.Null(Assert.Single(overview.Totals).OpenPnl);
        Assert.Null(overview.KillSwitchOn);
        Assert.Null((await console.SummaryAsync(null, CancellationToken.None)).LivePnl);
    }

    [Fact]
    public async Task The_summary_tells_an_account_what_of_its_own_is_real()
    {
        using var desk = await HoldingAsync(lots: 2);
        desk.Market.Quote(Call, 125m, 124.9m, 125m);
        desk.Route(LiveRouteModes.Off, 1, "TrendRiderV2");
        await using var scope = desk.Services.CreateAsyncScope();
        var console = scope.ServiceProvider.GetRequiredService<LiveTradingDesk>();

        foreach (long? asked in new long?[] { null, Owner })
        {
            var summary = await console.SummaryAsync(asked, CancellationToken.None);
            Assert.Equal(new LiveRouteBrief(Owner, Opener, "Live", 2), Assert.Single(summary.Routes));
            Assert.Equal(new LiveHeldBrief(10, Call, "LIVE", 2 * LotSize), Assert.Single(summary.Held));
            Assert.Equal((5m * 2 * LotSize, 0), (summary.LivePnl, summary.LiveTrades));
        }

        var other = await console.SummaryAsync(Owner + 1, CancellationToken.None);
        Assert.Empty(other.Routes);
        Assert.Empty(other.Held);
        Assert.Equal(0m, other.LivePnl);
    }

    [Fact]
    public async Task Shadow_is_never_counted_as_real_money()
    {
        using var desk = await HoldingAsync(LiveRouteModes.Shadow);
        desk.Market.Quote(Call, 150m, 150m, 150.1m);
        await using var scope = desk.Services.CreateAsyncScope();
        var summary = await scope.ServiceProvider.GetRequiredService<LiveTradingDesk>().SummaryAsync(null, CancellationToken.None);
        Assert.Equal("SHADOW", Assert.Single(summary.Held).Mode);
        Assert.Equal((0m, 0), (summary.LivePnl, summary.LiveTrades));
    }

    [Fact]
    public async Task Every_switch_is_logged_with_who_and_how_many_lots()
    {
        using var desk = new LiveDesk();
        await using var scope = desk.Services.CreateAsyncScope();
        var console = scope.ServiceProvider.GetRequiredService<LiveTradingDesk>();

        var (route, error, note) = await console.SetRouteAsync(Owner, Opener, "shadow", 1, "admin", CancellationToken.None);
        Assert.Null(error);
        Assert.Null(note);
        Assert.Equal(LiveRouteModes.Shadow, route!.Mode);

        (route, error, note) = await console.SetRouteAsync(Owner, Opener, "Live", 2, "admin", CancellationToken.None);
        Assert.Contains("switched off", note);                    // orders are off on the server

        var actions = desk.Lines().Where(x => x.Kind == "OwnerAction").Select(x => x.Message).ToList();
        Assert.Equal(2, actions.Count);
        Assert.Contains("Off → Shadow, 1 lot. By admin.", actions[0]);
        Assert.Contains("Shadow, 1 lot → Live, 2 lot", actions[1]);

        (route, error, _) = await console.SetRouteAsync(Owner, "NoSuchStrategy", "Shadow", 1, "admin", CancellationToken.None);
        Assert.Null(route);
        Assert.Contains("No run of", error);
        (_, error, _) = await console.SetRouteAsync(Owner, Opener, "YOLO", 1, "admin", CancellationToken.None);
        Assert.Contains("Off, Shadow or Live", error);
    }

    [Fact]
    public async Task A_script_is_listed_before_its_morning_run_starts()
    {
        // The desk's run is from the day before: the morning's run has not started yet.
        using var desk = new LiveDesk(IstTime.FromIst(new DateTime(2026, 12, 24, 8, 50, 0)));
        await using var scope = desk.Services.CreateAsyncScope();
        var console = scope.ServiceProvider.GetRequiredService<LiveTradingDesk>();

        var overview = await console.OverviewAsync(CancellationToken.None);

        var script = Assert.Single(overview.Scripts);
        Assert.Equal("Opener", script.Display);
        Assert.Equal(LiveRouteModes.Off, script.Mode);
        Assert.Empty(script.RunsToday);
        Assert.False(overview.OrdersEnabled);
        Assert.Contains("kill switch", overview.KillSwitchEffect);
    }

    [Fact]
    public async Task The_download_is_a_csv_a_spreadsheet_cannot_run()
    {
        using var desk = new LiveDesk();
        desk.Route(LiveRouteModes.Shadow, lots: 1);
        desk.Market.Quote(Call, 120m, 119.9m, 120m);
        await desk.Router.ProcessAsync(desk.Buy(), CancellationToken.None);

        await using var scope = desk.Services.CreateAsyncScope();
        var console = scope.ServiceProvider.GetRequiredService<LiveTradingDesk>();
        var (bytes, type, name) = await console.DownloadAsync(DateOnly.FromDateTime(IstTime.ToIst(Morning)), "csv", CancellationToken.None);
        string csv = System.Text.Encoding.UTF8.GetString(bytes);

        Assert.Equal("text/csv", type);
        Assert.Equal("openfno-live-log-2026-12-23.csv", name);
        Assert.Contains("id,time_ist,mode,kind", csv);
        Assert.Contains("SHADOW,Fill", csv);
        Assert.Equal("'=1+1", LiveTradingDesk.Csv("=1+1"));
        Assert.Equal("\"a,b\"", LiveTradingDesk.Csv("a,b"));
    }

    [Fact]
    public void The_log_masks_anything_that_looks_like_a_secret()
    {
        const string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjMifQ.abcDEF123_-x"; // pragma: allowlist secret
        string cleaned = LiveTradeLog.Clean($"token {jwt} from 203.0.113.9, order 250923000123456", 1000);

        Assert.DoesNotContain("eyJ", cleaned);
        Assert.DoesNotContain("203.0.113.9", cleaned);
        Assert.Contains("250923000123456", cleaned);              // order ids stay readable
    }

    // ------------------------------------------------------------------ pricing

    [Theory]
    [InlineData("BUY", 120.03, 119.9, 120.05, "the ask")]
    [InlineData("SELL", 120.03, 119.92, 119.90, "the bid")]
    [InlineData("BUY", null, null, 120.05, "the last trade + 1 tick (no ask)")]   // ltp 120.00
    [InlineData("SELL", null, null, 119.95, "the last trade − 1 tick (no bid)")]
    public void The_limit_is_the_touch_on_the_tick(string side, double? ask, double? bid, double expected, string from)
    {
        var quote = new LiveQuote(120m, (decimal?)bid, (decimal?)ask, Morning);
        var (limit, source) = LivePricing.Limit(side, quote, 0.05m)!.Value;
        Assert.Equal((decimal)expected, limit);
        Assert.Equal(from, source);
        Assert.Null(LivePricing.Limit("BUY", new LiveQuote(null, null, null, Morning), 0.05m));
    }

    // ------------------------------------------------------------------ the paper run

    [Fact]
    public async Task Paper_fills_reach_the_router_after_they_are_booked_and_replays_never_do()
    {
        var sink = new RecordingSink();
        using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>()
            .UseInMemoryDatabase($"live-hook-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        var live = new SimulationRun { UserId = Owner, Mode = PaperTradingService.LivePaperMode, Symbol = Index, Status = "Running", StrategyName = Opener, ParametersJson = "{}" };
        var replay = new SimulationRun { UserId = Owner, Mode = PaperTradingService.OfflineReplayMode, Symbol = Index, Status = "Running", StrategyName = Opener, ParametersJson = "{}" };
        db.SimulationRuns.AddRange(live, replay);
        db.LiveQuotesLatest.Add(new LiveQuoteLatest { Symbol = Call, LastTradedPrice = 120m, BidPrice = 119.9m, AskPrice = 120m, UpdatedUtc = Morning.AddSeconds(-1), RawPayload = "{}", SourceKey = "dhan" });
        db.SaveChanges();

        var paper = new PaperTradingService(db, RecapClockTests.Inert<IRiskManagementService>.Create(), new PositionGreeksTests.FixedLots(LotSize),
            PositionGreeksTests.Sessions(), Options.Create(new PaperFillOptions()), new FixedClock(Morning), liveOrders: sink);

        await paper.CreateSignalAsync(Signal(live.Id, "OPEN_GROUP", "BUY"));
        await paper.CreateSignalAsync(Signal(live.Id, "CLOSE_GROUP", "SELL", reason: "index trail"));
        await paper.CreateSignalAsync(Signal(replay.Id, "OPEN_GROUP", "BUY", price: 100m));

        Assert.Equal(2, sink.Fills.Count);
        Assert.Equal(("BUY", false), (sink.Fills[0].Side, sink.Fills[0].ClosedPosition));
        Assert.Equal(("SELL", true), (sink.Fills[1].Side, sink.Fills[1].ClosedPosition));
        Assert.Equal(120m, sink.Fills[0].PaperPrice);
        Assert.Equal(2, sink.Fills[0].Lots);
        Assert.Equal(Opener, sink.Fills[0].StrategyName);
        Assert.Equal("index trail", LiveIntent.From(sink.Fills[1]).Reason);
        Assert.All(sink.Fills, f => Assert.Equal(live.Id, f.RunId));

        // A sink that throws never undoes a paper fill.
        var throwing = new PaperTradingService(db, RecapClockTests.Inert<IRiskManagementService>.Create(), new PositionGreeksTests.FixedLots(LotSize),
            PositionGreeksTests.Sessions(), Options.Create(new PaperFillOptions()), new FixedClock(Morning), liveOrders: new ThrowingSink());
        await throwing.CreateSignalAsync(Signal(live.Id, "OPEN_GROUP", "BUY"));
        Assert.Equal(1, db.PaperPositions.Count(x => x.SimulationRunId == live.Id && x.Status == "Open"));
    }

    [Fact]
    public void The_container_builds_the_router_as_the_api_registers_it_and_hands_it_to_the_paper_engine()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddHttpClient()
            .AddDbContext<TradingDbContext>(o => o.UseInMemoryDatabase($"live-di-{Guid.NewGuid():N}"))
            .AddSingleton(PositionGreeksTests.Sessions())
            .AddScoped(_ => RecapClockTests.Inert<IRiskManagementService>.Create())
            .AddScoped<ILotSizeResolver>(_ => new PositionGreeksTests.FixedLots(LotSize))
            .AddScoped<IPaperTradingService, PaperTradingService>();
        services.AddSingleton<Infrastructure.Providers.Upstox.UpstoxInstruments>();
        LiveTradingRegistration.AddLiveTrading(services, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var router = provider.GetRequiredService<LiveOrderRouter>();
        Assert.Same(router, provider.GetRequiredService<ILiveOrderSink>());
        Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is LiveTradingClock);
        Assert.Same(provider.GetRequiredService<LiveTradingClock>(), provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<LiveTradingClock>().Single());

        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<LiveTradingDesk>());
        var paper = scope.ServiceProvider.GetRequiredService<IPaperTradingService>();
        var sink = typeof(PaperTradingService).GetField("_liveOrders", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(paper);
        Assert.Same(router, sink);
    }

    private static CreateSimulationSignalRequest Signal(long runId, string type, string side, decimal? price = null, string? reason = null) => new()
    {
        SimulationRunId = runId,
        StrategyName = Opener,
        SignalType = type,
        TimestampUtc = Morning,
        GroupId = "G1",
        MetadataJson = reason is null ? "{}" : $"{{\"reason\":\"{reason}\"}}",
        Legs = [new SimulationSignalLegRequest { Symbol = Call, Side = side, Quantity = 2, Price = price }],
    };

    // ------------------------------------------------------------------ the desk under test

    private static Step Fill() => new(Filled: -1, Final: true);

    private static Step Rest() => new(Filled: 0, Final: false);

    private static Step Part(int units) => new(Filled: units, Final: false);

    /// <summary>What the scripted broker does with one order: fill it (−1 = all), part fill it, or leave it resting.</summary>
    private sealed record Step(int Filled, bool Final);

    private sealed class LiveDesk : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly string _db = $"live-{Guid.NewGuid():N}";
        private readonly FixedClock _clock;

        /// <param name="venue">Makes the live venue; the scripted one when null.</param>
        public LiveDesk(DateTime? now = null, Func<FakeMarket, FakeBroker, ILiveVenue>? venue = null)
        {
            _clock = new FixedClock(now ?? Morning);
            Market = new FakeMarket(_clock);
            var services = new ServiceCollection();
            services.AddDbContext<TradingDbContext>(o => o
                .UseInMemoryDatabase(_db)
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
            services.AddScoped<ISystemNotifier>(_ => new Notifier(Alerts));
            services.AddSingleton<ILiveMarket>(Market);
            services.AddSingleton<ILiveBrokerAccount>(Broker);
            var options = new StaticOptions<LiveTradingOptions>(new LiveTradingOptions());
            services.AddSingleton<IOptionsMonitor<LiveTradingOptions>>(options);
            services.AddSingleton<IOptionsMonitor<Infrastructure.Providers.Upstox.UpstoxSettings>>(
                new StaticOptions<Infrastructure.Providers.Upstox.UpstoxSettings>(new Infrastructure.Providers.Upstox.UpstoxSettings()));
            services.AddSingleton(sp => new LiveTradeLog(sp.GetRequiredService<IServiceScopeFactory>(), options, _clock, NullLogger<LiveTradeLog>.Instance));
            services.AddSingleton<ILiveVenues>(sp => new Venues(new ShadowVenue(Market, _clock), venue?.Invoke(Market, Broker) ?? Live));
            services.AddSingleton(sp => new LiveOrderRouter(sp.GetRequiredService<IServiceScopeFactory>(), Market, Broker, sp.GetRequiredService<ILiveVenues>(),
                sp.GetRequiredService<LiveTradeLog>(), options, _clock, NullLogger<LiveOrderRouter>.Instance, (_, _) => Task.CompletedTask));
            services.AddSingleton(sp => new LiveTradingClock(sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<LiveOrderRouter>(),
                Broker, Market, sp.GetRequiredService<LiveTradeLog>(), options, NullLogger<LiveTradingClock>.Instance) { StartDelay = TimeSpan.Zero });
            services.AddScoped<LiveTradingDesk>();
            _services = services.BuildServiceProvider();

            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            db.SimulationRuns.Add(new SimulationRun { Id = 10, UserId = Owner, Mode = PaperTradingService.LivePaperMode, Symbol = Index, Status = "Running", StrategyName = Opener, ParametersJson = "{}", CreatedUtc = Morning.AddHours(-1) });
            db.SaveChanges();
            Market.Quote(Index, 25_400m, null, null);
        }

        public IServiceProvider Services => _services;

        public FakeMarket Market { get; }

        public FakeBroker Broker { get; } = new();

        public ScriptedVenue Live { get; } = new();

        public List<(string Title, string Message)> Alerts { get; } = [];

        private LiveOrderRouter? _restarted;

        public LiveOrderRouter Router => _restarted ?? _services.GetRequiredService<LiveOrderRouter>();

        /// <summary>A new router on the same database: what a restart of the API leaves.</summary>
        public void Restart() => _restarted = new LiveOrderRouter(_services.GetRequiredService<IServiceScopeFactory>(), Market, Broker,
            _services.GetRequiredService<ILiveVenues>(), _services.GetRequiredService<LiveTradeLog>(),
            _services.GetRequiredService<IOptionsMonitor<LiveTradingOptions>>(), _clock, NullLogger<LiveOrderRouter>.Instance, (_, _) => Task.CompletedTask);

        public void Advance(TimeSpan by) => _clock.Now += by;

        /// <summary>One look of the clock at the exits that are owed, and the work it queues.</summary>
        public async Task<int> SweepAsync()
        {
            int owed = await Router.RetryExitsAsync(live: true, CancellationToken.None);
            await Router.DrainAsync(TimeSpan.FromSeconds(10));
            return owed;
        }

        /// <summary>One tick's work on exits and SL orders.</summary>
        public async Task LookAsync()
        {
            await SweepAsync();
            await Router.WatchSlAsync(live: true, CancellationToken.None);
            await Router.DrainAsync(TimeSpan.FromSeconds(10));
        }

        /// <summary>SL orders switched off, and the one that rests forgotten.</summary>
        public void WithoutSl()
        {
            _services.GetRequiredService<IOptionsMonitor<LiveTradingOptions>>().CurrentValue.BrokerSl = false;
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            foreach (var row in db.LivePositions) (row.SlTag, row.SlOrderId, row.SlQuantity) = (null, null, null);
            db.SaveChanges();
        }

        public void Halt(string reason)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            db.LiveRoutes.Single(x => x.StrategyName == Opener).HaltReason = reason;
            db.SaveChanges();
        }

        public async Task<bool> ClearAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<LiveTradingDesk>().ClearHaltAsync(Owner, Opener, "admin", CancellationToken.None);
        }

        public LiveTradingClock Clock => _services.GetRequiredService<LiveTradingClock>();

        public void Route(string mode, int lots, string strategy = Opener)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var route = db.LiveRoutes.SingleOrDefault(x => x.UserId == Owner && x.StrategyName == strategy);
            if (route is null) db.LiveRoutes.Add(route = new LiveRoute { UserId = Owner, StrategyName = strategy, UpdatedBy = "test" });
            route.Mode = mode;
            route.Lots = lots;
            db.SaveChanges();
        }

        public LiveRoute RouteRow(string strategy = Opener)
        {
            using var scope = _services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<TradingDbContext>().LiveRoutes.AsNoTracking().Single(x => x.StrategyName == strategy);
        }

        public List<LiveTradeEvent> Lines()
        {
            using var scope = _services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<TradingDbContext>().LiveTradeEvents.AsNoTracking().OrderBy(x => x.Id).ToList();
        }

        public List<LivePosition> Positions()
        {
            using var scope = _services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<TradingDbContext>().LivePositions.AsNoTracking().OrderBy(x => x.Id).ToList();
        }

        public LiveIntent Buy(decimal paperPrice = 120m, string strategy = Opener, long runId = 10, string symbol = Call, int paperLots = 2) =>
            new(Owner, strategy, runId, Index, symbol, "BUY", paperLots, paperPrice, false, "signal", null, "OPEN_GROUP");

        public LiveIntent Sell(decimal paperPrice = 150m, string? reason = null, bool closed = true, int paperLots = 2) =>
            new(Owner, Opener, 10, Index, Call, "SELL", paperLots, paperPrice, closed, "signal", reason, "CLOSE_GROUP");

        public void Dispose()
        {
            _restarted?.Dispose();
            _services.Dispose();
        }
    }

    private sealed class Venues(ShadowVenue shadow, ILiveVenue live) : ILiveVenues
    {
        public ILiveVenue For(string mode) => mode == "LIVE" ? live : shadow;
    }

    private sealed class ScriptedVenue : ILiveVenue
    {
        private readonly Queue<Step> _steps = new();
        private readonly Dictionary<string, (Step Step, int Quantity)> _orders = [];

        public string Mode => "LIVE";

        public int Attempts { get; private set; }

        public int Placed { get; private set; }

        public int Cancelled { get; private set; }

        public List<int> Quantities { get; } = [];

        public string? RefuseNext { get; set; }

        public bool UnknownNext { get; set; }

        public bool CancelFails { get; set; }

        /// <summary>Runs on every read: something that happens while an order rests.</summary>
        public Action? OnRead { get; set; }

        public void Script(params Step[] steps)
        {
            foreach (var s in steps) _steps.Enqueue(s);
        }

        public Task<VenueOrder> PlaceAsync(string symbol, string side, int lots, int quantity, decimal limit, CancellationToken cancellationToken)
        {
            Attempts++;
            Steps.Add(side);
            if (RefuseNext is { } refuse)
            {
                RefuseNext = null;
                throw new LiveOrderRefusedException(refuse, byDesk: false);
            }

            if (UnknownNext)
            {
                UnknownNext = false;
                throw new LiveOrderUnknownException("No answer.", "ofno-0123456789ab");
            }

            Placed++;
            Quantities.Add(quantity);
            string tag = $"ofno-{Placed:000000000000}";
            _orders[tag] = (_steps.Count > 0 ? _steps.Dequeue() : Rest(), quantity);
            return Task.FromResult(new VenueOrder(tag, [$"OID{Placed}"], symbol, side, quantity, limit));
        }

        /// <summary>The SL orders sent, apart from the orders above.</summary>
        public List<VenueOrder> Sls { get; } = [];

        /// <summary>Where every SL order stands.</summary>
        public VenueState Sl { get; set; } = Waiting;

        public static VenueState Waiting => new(0, null, false, false, "trigger pending");

        /// <summary>What happened at the broker, in order.</summary>
        public List<string> Steps { get; } = [];

        public string? RefuseSl { get; set; }

        public bool SlUnknown { get; set; }

        public bool SlCancelFails { get; set; }

        public bool SlReadFails { get; set; }

        public VenueOrder PrepareSl(string symbol, int quantity, decimal trigger, decimal limit) =>
            new($"ofno-sl{Sls.Count + 1:0000000000}", [], symbol, "SELL", quantity, limit, trigger);

        public Task<VenueOrder> PlaceSlAsync(VenueOrder sl, int lots, CancellationToken cancellationToken)
        {
            Steps.Add("sl");
            if (RefuseSl is { } why) throw new LiveOrderRefusedException(why, byDesk: false);
            if (SlUnknown) throw new LiveOrderUnknownException("No answer.", sl.Tag);
            Sls.Add(sl with { OrderIds = [$"SL{Sls.Count + 1}"] });
            return Task.FromResult(Sls[^1]);
        }

        public Task<VenueState> ReadAsync(VenueOrder order, CancellationToken cancellationToken)
        {
            if (order.Trigger is not null) return SlReadFails ? throw new HttpRequestException("connection reset") : Task.FromResult(Sl);
            OnRead?.Invoke();
            var (step, quantity) = _orders[order.Tag];
            int filled = step.Filled < 0 ? quantity : step.Filled;
            return Task.FromResult(new VenueState(filled, filled > 0 ? order.Limit : null, step.Final, false, step.Final ? "complete" : "open"));
        }

        public Task<VenueState> CancelAsync(VenueOrder order, CancellationToken cancellationToken)
        {
            if (order.Trigger is not null)
            {
                Steps.Add("sl cancel");
                if (SlCancelFails) throw new HttpRequestException("connection reset");
                return Task.FromResult(Sl.Final || !Sl.Found ? Sl : Sl with { Final = true, Status = "cancelled" });
            }

            Cancelled++;
            if (CancelFails) throw new HttpRequestException("connection reset");
            var (step, quantity) = _orders[order.Tag];
            int filled = step.Filled < 0 ? quantity : step.Filled;
            return Task.FromResult(new VenueState(filled, filled > 0 ? order.Limit : null, true, false, "cancelled"));
        }
    }

    private sealed class FakeMarket(TimeProvider clock) : ILiveMarket
    {
        public bool KillSwitchFails { get; set; }

        private readonly Dictionary<string, LiveQuote> _quotes = new(StringComparer.Ordinal);

        public bool KillSwitch { get; set; }

        public int PaperLots { get; set; }

        public bool LotSizeFails { get; set; }

        public bool QuoteFails { get; set; }

        public void Quote(string symbol, decimal ltp, decimal? bid, decimal? ask, TimeSpan? age = null) =>
            _quotes[symbol] = new LiveQuote(ltp, bid, ask, clock.GetUtcNow().UtcDateTime - (age ?? TimeSpan.FromSeconds(1)));

        public Task<LiveQuote?> QuoteAsync(string symbol, CancellationToken cancellationToken) =>
            QuoteFails ? throw new InvalidOperationException("database down") : Task.FromResult(_quotes.TryGetValue(symbol, out var q) ? q : null);

        public Task<int> LotSizeAsync(string symbol, CancellationToken cancellationToken) =>
            LotSizeFails ? throw new InvalidOperationException("database down") : Task.FromResult(LotSize);

        /// <summary>The market opens at this moment.</summary>
        public DateTime ClosedUntil { get; set; } = DateTime.MinValue;

        public string? WhyClosed(string symbol, DateTime utcNow) => utcNow < ClosedUntil ? "the NSE market is closed" : null;

        public Task<bool> KillSwitchOnAsync(CancellationToken cancellationToken) => 
            KillSwitchFails ? throw new InvalidOperationException("database down") : Task.FromResult(KillSwitch);

        public Task<int> PaperOpenLotsAsync(long runId, string symbol, CancellationToken cancellationToken) => Task.FromResult(PaperLots);
    }

    private sealed class FakeBroker : ILiveBrokerAccount
    {
        public string? NotReady { get; set; }

        public decimal? Margin { get; set; } = 1_000_000m;

        public Dictionary<string, decimal> Net { get; } = new(StringComparer.Ordinal);

        public Task<string?> WhyNotReadyAsync(CancellationToken cancellationToken) => Task.FromResult(NotReady);

        public Task<decimal?> AvailableMarginAsync(CancellationToken cancellationToken) => Task.FromResult(Margin);

        public Task<decimal?> TickSizeAsync(string symbol, CancellationToken cancellationToken) => Task.FromResult<decimal?>(0.05m);

        public bool NetFails { get; set; }

        /// <summary>A contract the desk cannot name at the broker.</summary>
        public string? Unnamed { get; set; }

        public bool CancelOpenFails { get; set; }

        /// <summary>What the desk's own orders came to, where that is not all of <see cref="Net"/>.</summary>
        public Dictionary<string, decimal> DeskNet { get; } = new(StringComparer.Ordinal);

        /// <summary>Desk orders still open, by contract.</summary>
        public Dictionary<string, string> Open { get; } = new(StringComparer.Ordinal);

        /// <summary>Contracts the desk did not ask about.</summary>
        public List<BrokerContract> Others { get; } = [];

        public Task<IReadOnlyList<BrokerContract>> ContractsAsync(IReadOnlyCollection<string> symbols, IReadOnlySet<string> known, CancellationToken cancellationToken) =>
            NetFails ? throw new HttpRequestException("connection reset")
            : Task.FromResult<IReadOnlyList<BrokerContract>>([.. symbols.Where(s => s != Unnamed).Select(s =>
                new BrokerContract(s, Net.GetValueOrDefault(s), DeskNet.GetValueOrDefault(s, Net.GetValueOrDefault(s)), [], Open.GetValueOrDefault(s))), .. Others]);

        public Task<IReadOnlyDictionary<string, decimal>> NetPositionsAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken) =>
            NetFails ? throw new HttpRequestException("connection reset")
            : Task.FromResult<IReadOnlyDictionary<string, decimal>>(symbols.Where(s => s != Unnamed).ToDictionary(s => s, s => Net.GetValueOrDefault(s), StringComparer.Ordinal));

        /// <summary>The tags the start was told to keep.</summary>
        public IReadOnlySet<string>? Kept { get; private set; }

        public Task<int> CancelOpenDeskOrdersAsync(IReadOnlySet<string> keep, CancellationToken cancellationToken)
        {
            if (CancelOpenFails) throw new HttpRequestException("connection reset");
            Kept = keep;
            return Task.FromResult(0);
        }
    }

    private sealed class Notifier(List<(string Title, string Message)> alerts) : ISystemNotifier
    {
        public Task NotifyAsync(NotificationCategory category, NotificationSeverity severity, string title, string message,
            string? underlying = null, string? symbol = null, long? simulationRunId = null, CancellationToken cancellationToken = default)
        {
            lock (alerts) alerts.Add((title, message));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSink : ILiveOrderSink
    {
        public List<LiveBookedFill> Fills { get; } = [];

        public void Booked(LiveBookedFill fill) => Fills.Add(fill);
    }

    private sealed class ThrowingSink : ILiveOrderSink
    {
        public void Booked(LiveBookedFill fill) => throw new InvalidOperationException("router down");
    }

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public DateTime Now { get; set; } = utc;

        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(Now, DateTimeKind.Utc));
    }

    private sealed class StaticOptions<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
