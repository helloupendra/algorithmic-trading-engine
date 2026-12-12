using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Domain.ValueObjects;
using AlgoTrading.Infrastructure;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The F&amp;O stock option chains: the window Dhan counts chain calls in, the
/// share of each round the stocks get (only what the index chains leave), the
/// sweep's order and its pause after a refusal, the strikes kept, and the
/// after-close pull of the contracts' minute bars.
/// </summary>
public class DhanStockChainTests
{
    // ------------------------------------------------------------ the chain window

    [Fact]
    public void Under_the_documented_rule_ten_calls_in_eight_seconds_pass_and_the_eleventh_waits_for_the_first_to_age_out()
    {
        var clock = new DhanRateGateTests.AdvancingClock();
        var window = new DhanCallWindow(10, TimeSpan.FromSeconds(8), clock);

        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(TimeSpan.Zero, window.WaitBeforeNext());
            window.Record();
            clock.Advance(TimeSpan.FromMilliseconds(500));
        }

        // 5.0 s in: ten calls, the first at 0 s, so the eleventh may go at 8.0 s.
        Assert.Equal(TimeSpan.FromSeconds(3), window.WaitBeforeNext());
        Assert.Equal(10, window.InSpan());

        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.Zero, window.WaitBeforeNext());
        window.Record();

        // It slides: now the second call, at 0.5 s, is the one to age out.
        Assert.Equal(TimeSpan.FromMilliseconds(500), window.WaitBeforeNext());
    }

    [Fact]
    public void Under_the_window_measured_on_3_Dec_an_eleventh_call_nine_seconds_after_the_first_waits_out_the_minute()
    {
        // Ten stock chains 0.9 s apart were answered on 3 Dec 2026; the eleventh,
        // at 9.0 s, was refused with 805. The configured window holds it back.
        var clock = new DhanRateGateTests.AdvancingClock();
        var window = new DhanCallWindow(10, TimeSpan.FromSeconds(new DhanChainPollerSettings().ChainWindowSeconds), clock);
        for (int i = 0; i < 10; i++)
        {
            window.Record();
            clock.Advance(TimeSpan.FromMilliseconds(900));
        }

        Assert.Equal(TimeSpan.FromSeconds(51), window.WaitBeforeNext());
    }

    [Fact]
    public async Task The_gate_counts_every_request_by_class_and_day_and_records_only_chain_calls_in_the_window()
    {
        var clock = new DhanRateGateTests.AdvancingClock();
        var gate = new DhanRateGate(Enum.GetValues<DhanRateClass>().ToDictionary(c => c, _ => TimeSpan.Zero), clock);

        foreach (var c in new[] { DhanRateClass.OptionChain, DhanRateClass.OptionChain, DhanRateClass.Data, DhanRateClass.Data, DhanRateClass.Data, DhanRateClass.Quote })
            await gate.SendAsync(c, () => Task.FromResult(0), default);

        var today = gate.Today();
        Assert.Equal((2L, 3L, 1L, 6L), (today.OptionChain, today.Data, today.Quote, today.Total));
        Assert.Equal(2, gate.ChainCalls.InSpan());

        // A request that was never sent is not counted.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.SendAsync(DhanRateClass.Data, () => Task.FromResult(0), cancelled.Token));
        Assert.Equal(6, gate.Today().Total);

        // The next IST day starts from nothing.
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, gate.Today().Total);
    }

    [Fact]
    public void Dhans_too_many_requests_answer_reads_as_rate_limited_not_as_a_dead_token()
    {
        // The answer the eleventh chain got on 3 Dec 2026.
        var refused = DhanApiClient.Describe(429,
            """{"data":{"805":"Too many requests. Further requests may result in the user being blocked."},"status":"failed"}""");

        Assert.True(refused.IsRateLimited);
        Assert.False(refused.IsAuthFailure);
        Assert.False(refused.StopsEverything);
        Assert.True(DhanApiClient.Describe(200, """{"errorType":"Rate_Limit","errorCode":"DH-904","errorMessage":"Too many requests"}""").IsRateLimited);
        Assert.False(DhanApiClient.Describe(400, """{"data":{"814":"Invalid Request"},"status":"failed"}""").IsRateLimited);
    }

    // ------------------------------------------------------------ the schedule

    [Fact]
    public void The_stocks_get_only_what_the_index_chains_leave_of_the_round()
    {
        Assert.Equal(2, DhanStockChainSchedule.Budget(10, indexCalls: 8));
        Assert.Equal(1, DhanStockChainSchedule.Budget(10, indexCalls: 9));
        Assert.Equal(0, DhanStockChainSchedule.Budget(10, indexCalls: 10));
        Assert.Equal(0, DhanStockChainSchedule.Budget(10, indexCalls: 14));
        Assert.Equal(10, DhanStockChainSchedule.Budget(10, indexCalls: 0));
    }

    [Fact]
    public void No_stock_chain_is_asked_for_after_the_rounds_last_chain_slot()
    {
        var start = new DateTime(2026, 12, 7, 4, 0, 0, DateTimeKind.Utc);

        // Ten 3.1 s slots: the last is sent 27.9 s in. A stock asked for one slot
        // earlier (24.8 s) is sent in it; the slack absorbs the calls' drift.
        var latest = DhanStockChainSchedule.LatestStart(start, 10, TimeSpan.FromMilliseconds(3100));
        Assert.Equal(TimeSpan.FromSeconds(24.8) + DhanStockChainSchedule.Slack, latest - start);
        Assert.True(latest - start < TimeSpan.FromSeconds(31), "within the span Dhan is known to count over");
        Assert.Equal(TimeSpan.FromMilliseconds(3100), DhanRateGate.ChainSpacing);
    }

    [Fact]
    public void Every_stock_is_reached_before_any_is_asked_for_twice()
    {
        var stocks = new[] { Stock("TCS"), Stock("INFY"), Stock("RELIANCE"), Stock("SBIN") };
        var noon = new DateTime(2026, 12, 7, 6, 30, 0, DateTimeKind.Utc);
        var asked = new Dictionary<string, DateTime>
        {
            ["TCS"] = noon.AddMinutes(-1),
            ["INFY"] = noon.AddMinutes(-30),
        };

        // Never asked first, by name; then the longest since asked.
        Assert.Equal(new[] { "RELIANCE", "SBIN", "INFY" }, DhanStockChainSchedule.Pick(stocks, asked, 3).Select(s => s.Name));
        Assert.Empty(DhanStockChainSchedule.Pick(stocks, asked, 0));
        Assert.Equal(4, DhanStockChainSchedule.Pick(stocks, asked, 9).Count);
    }

    [Fact]
    public void A_refusal_pauses_the_stocks_for_longer_each_time_in_a_row()
    {
        Assert.Equal(new[] { 5d, 10, 20, 40, 40 }, new[] { 1, 2, 3, 4, 9 }.Select(n => DhanStockChainSchedule.PauseAfter(n).TotalMinutes));
    }

    [Fact]
    public void The_chain_is_cut_to_the_strikes_around_the_money_by_its_own_price()
    {
        var rows = Enumerable.Range(0, 21).Select(i => new DhanChainRow(1000m + 10 * i, Side(), Side())).ToList();
        var chain = new DhanOptionChain("RELIANCE", new DateOnly(2026, 12, 29), 1103.4m, rows);

        Assert.Equal(new[] { 1080m, 1090m, 1100m, 1110m, 1120m }, DhanChainRows.Window(chain, 2).Rows.Select(r => r.Strike));
        Assert.Equal(21, DhanChainRows.Window(chain, 10).Rows.Count);
        // ATM is the lowest strike: ten above it, none below.
        Assert.Equal(11, DhanChainRows.Window(chain with { UnderlyingPrice = 990m }, 10).Rows.Count);
        Assert.Empty(DhanChainRows.Window(chain with { UnderlyingPrice = null }, 10).Rows);
    }

    [Fact]
    public void A_pass_ends_when_every_stock_has_been_asked_for_once()
    {
        var state = new DhanStockChainState(new PortfolioTestKit.Monitor<DhanSettings>(new DhanSettings()));
        var now = DateTime.UtcNow;

        Assert.Null(state.Record(new DhanChainOutcome("TCS", now, "recorded", "42 rows", Rows: 42), universeSize: 2));
        Assert.Null(state.Record(new DhanChainOutcome("TCS", now, "recorded", "42 rows", Rows: 42), universeSize: 2));
        var pass = state.Record(new DhanChainOutcome("INFY", now, "failed", "no contracts"), universeSize: 2);

        Assert.NotNull(pass);
        Assert.Equal((1, 2, 2, 1), (pass!.Number, pass.Stocks, pass.Recorded, pass.Failed));
        var sweep = state.Sweep();
        Assert.Equal((2, 0, 84, 1), (sweep.Pass, sweep.Reached, sweep.Rows, sweep.Failed));
    }

    // ------------------------------------------------------------ universe

    [Fact]
    public async Task The_universe_is_every_stock_with_a_future_a_Dhan_id_and_an_option_expiry()
    {
        await using var db = Db();
        var today = IstTime.DateOf(DateTime.UtcNow);
        AddStock(db, "RELIANCE", 2885, today.AddDays(20), 1340m, 1350m);
        db.Instruments.Add(Option("RELIANCE", today.AddDays(48), 1350m, "CE"));   // next month: not the near one
        AddStock(db, "TCS", 11536, today.AddDays(20), 3000m);
        db.Instruments.Add(Future("NOID", today.AddDays(20)));                      // no Dhan id
        db.Instruments.Add(Future("NOOPT", today.AddDays(20)));                     // no options listed
        db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = "dhan", CanonicalSymbol = "NSE:NOOPT-EQ", VendorSymbol = "NSE_EQ:9:EQUITY" });
        db.Instruments.Add(new Instrument { Symbol = "NSE:NIFTYFUT", Exchange = "NSE", Segment = "FO", InstrumentType = "FUT", Underlying = "NIFTY", ExpiryDate = today.AddDays(20), IsEnabled = true });
        await db.SaveChangesAsync();

        var universe = await DhanStockUniverseBuilder.BuildAsync(db, today);

        Assert.Equal(new[] { "RELIANCE", "TCS" }, universe.Stocks.Select(s => s.Name));
        var reliance = universe.Stocks[0];
        Assert.Equal(new DhanInstrument("NSE_EQ", 2885, "EQUITY"), reliance.Instrument);
        Assert.Equal(today.AddDays(20), reliance.Expiry);
        Assert.Contains(universe.Warnings, w => w.Contains("no Dhan id") && w.Contains("NOID"));
        Assert.Contains(universe.Warnings, w => w.Contains("no option expiry") && w.Contains("NOOPT"));
    }

    // ------------------------------------------------------------ one stock's chain

    [Fact]
    public async Task A_stocks_chain_is_asked_for_on_its_cash_instrument_and_its_strikes_around_the_money_stored()
    {
        await using var db = Db();
        var today = IstTime.DateOf(DateTime.UtcNow);
        var expiry = today.AddDays(20);
        AddStock(db, "RELIANCE", 2885, expiry, 1320m, 1330m, 1340m, 1350m, 1360m, 1370m, 1380m);
        await db.SaveChangesAsync();
        var dhan = new FakeDhan { StockChain = StockChainBody(1349.1m, 1320m, 1330m, 1340m, 1350m, 1360m, 1370m, 1380m) };
        var recorder = ChainRecorder(db, dhan, Gate());

        var outcome = await recorder.RecordStockAsync(new DhanStockUnderlying("RELIANCE", new("NSE_EQ", 2885, "EQUITY"), expiry), 2, DateTime.UtcNow.AddSeconds(30), default);

        Assert.Equal("recorded", outcome.State);
        Assert.Equal(10, outcome.Rows);
        using var body = JsonDocument.Parse(dhan.Requests.Single(r => r.Path == "/optionchain").Body);
        Assert.Equal(2885, body.RootElement.GetProperty("UnderlyingScrip").GetInt64());
        Assert.Equal("NSE_EQ", body.RootElement.GetProperty("UnderlyingSeg").GetString());
        Assert.Equal(expiry.ToString("yyyy-MM-dd"), body.RootElement.GetProperty("Expiry").GetString());

        var stored = await db.OptionChainSnapshots.ToListAsync();
        Assert.Equal(new[] { 1330m, 1340m, 1350m, 1360m, 1370m }, stored.Select(s => s.StrikePrice).Distinct().Order());
        Assert.All(stored, s => Assert.Equal(("RELIANCE", "dhan", 1349.1m), (s.Underlying, s.SourceKey, s.SpotPrice)));
        Assert.NotNull(stored.Single(s => s.StrikePrice == 1350m && s.OptionType == "CE").Delta);
    }

    [Fact]
    public async Task A_stock_chain_refused_as_too_many_requests_is_told_apart()
    {
        await using var db = Db();
        var expiry = IstTime.DateOf(DateTime.UtcNow).AddDays(20);
        AddStock(db, "RELIANCE", 2885, expiry, 1350m);
        await db.SaveChangesAsync();
        var dhan = new FakeDhan { RefuseScrips = { 2885 } };

        var outcome = await ChainRecorder(db, dhan, Gate()).RecordStockAsync(
            new DhanStockUnderlying("RELIANCE", new("NSE_EQ", 2885, "EQUITY"), expiry), 10, DateTime.UtcNow.AddSeconds(30), default);

        Assert.Equal("rate-limited", outcome.State);
        Assert.Contains("805", outcome.Detail);
        Assert.Empty(db.OptionChainSnapshots);
    }

    // ------------------------------------------------------------ a whole round

    [Fact]
    public async Task A_round_asks_the_index_chain_first_and_gives_the_stocks_only_what_it_left()
    {
        using var desk = Desk.Create(chainCallsPerRound: 4);
        await desk.SeedAsync();

        var round = await desk.Poller.RunRoundAsync(DateTime.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), default);

        // The expiry list and the index chain, then three stocks in the four calls'
        // remainder: the index chain counts as one, its expiry list as none.
        Assert.Equal(new[] { "list 13", "chain 13", "chain 101", "chain 102", "chain 103" }, desk.Dhan.Calls());
        Assert.NotNull(round);
        Assert.Equal(new[] { "STKA", "STKB", "STKC" }, round!.Outcomes.Select(o => o.Underlying));
        Assert.All(round.Outcomes, o => Assert.Equal("recorded", o.State));
        Assert.Equal("recorded", desk.Index.Outcomes.Single().State);

        // Next round: the index chain again, first; then STKD, never asked, and the two asked longest ago.
        desk.Dhan.Requests.Clear();
        round = await desk.Poller.RunRoundAsync(DateTime.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), default);
        Assert.Equal(new[] { "chain 13", "chain 104", "chain 101", "chain 102" }, desk.Dhan.Calls());

        // STKD was the last of the four not yet reached: the first pass ended with it.
        Assert.Equal(1, round!.PassCompleted?.Number);
        Assert.Equal((2, 2, 4), (round.Sweep.Pass, round.Sweep.Reached, round.Sweep.Stocks));
    }

    [Fact]
    public async Task When_the_index_chains_use_the_whole_round_no_stock_is_asked_for()
    {
        using var desk = Desk.Create(chainCallsPerRound: 1);
        await desk.SeedAsync();

        var round = await desk.Poller.RunRoundAsync(DateTime.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), default);

        Assert.Equal(new[] { "list 13", "chain 13" }, desk.Dhan.Calls());
        Assert.Empty(round!.Outcomes);
        Assert.Equal("the index chains used the round's chain calls", round.Skipped);
    }

    [Fact]
    public async Task After_a_refused_stock_chain_the_stocks_stand_back_and_the_index_chain_is_asked_as_before()
    {
        using var desk = Desk.Create(chainCallsPerRound: 4);
        await desk.SeedAsync();
        desk.Dhan.RefuseScrips.Add(102);

        var first = await desk.Poller.RunRoundAsync(DateTime.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), default);

        // STKA recorded, STKB refused, and nothing more asked that round.
        Assert.Equal(new[] { "list 13", "chain 13", "chain 101", "chain 102" }, desk.Dhan.Calls());
        Assert.Equal(new[] { "recorded", "rate-limited" }, first!.Outcomes.Select(o => o.State));
        Assert.NotNull(first.Sweep.PausedUntilUtc);
        var pause = first.Sweep.PausedUntilUtc!.Value - DateTime.UtcNow;
        Assert.InRange(pause.TotalMinutes, 4.9, 5.0);

        desk.Dhan.Requests.Clear();
        var second = await desk.Poller.RunRoundAsync(DateTime.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), default);

        Assert.Equal(new[] { "chain 13" }, desk.Dhan.Calls());
        Assert.Empty(second!.Outcomes);
        Assert.StartsWith("paused until", second.Skipped);
        Assert.Equal("recorded", desk.Index.Outcomes.Single().State);
    }

    [Fact]
    public async Task An_index_chain_refused_as_too_many_requests_pauses_the_stocks_before_they_ask()
    {
        using var desk = Desk.Create(chainCallsPerRound: 4);
        await desk.SeedAsync();
        desk.Dhan.RefuseScrips.Add(13);

        var round = await desk.Poller.RunRoundAsync(DateTime.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), default);

        Assert.Equal(new[] { "list 13", "chain 13" }, desk.Dhan.Calls());
        Assert.Equal("rate-limited", desk.Index.Outcomes.Single().State);
        Assert.StartsWith("paused until", round!.Skipped);
    }

    [Fact]
    public async Task A_restart_in_the_session_goes_on_from_the_stocks_not_yet_recorded_today()
    {
        using var desk = Desk.Create(chainCallsPerRound: 4);
        await desk.SeedAsync();
        // Five minutes ago, but never before today's IST midnight: run at 00:04 IST, five minutes ago
        // was yesterday and STKA counted as not recorded today (13 Dec 2026).
        DateTime nowUtc = DateTime.UtcNow;
        DateTime todayStartUtc = DateOnly.FromDateTime(nowUtc.AddMinutes(330)).ToDateTime(TimeOnly.MinValue).AddMinutes(-330);
        DateTime capturedUtc = nowUtc.AddMinutes(-5) < todayStartUtc ? todayStartUtc : nowUtc.AddMinutes(-5);
        await desk.WithDbAsync(async db =>
        {
            // STKA's chain was stored this morning, before the restart.
            db.OptionChainSnapshots.Add(new OptionChainSnapshot
            {
                Underlying = "STKA", ExpiryDate = desk.StockExpiry, StrikePrice = 100m, OptionType = "CE", Symbol = "NSE:STKA100CE",
                CapturedUtc = DateTime.SpecifyKind(capturedUtc, DateTimeKind.Utc), SpotPrice = 101m, SourceKey = "dhan",
            });
            await db.SaveChangesAsync();
        });

        await desk.Poller.RunRoundAsync(DateTime.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), default);

        Assert.Equal(new[] { "list 13", "chain 13", "chain 102", "chain 103", "chain 104" }, desk.Dhan.Calls());
    }

    [Fact]
    public async Task No_stock_is_asked_for_late_in_the_round_while_NSE_is_closed_or_while_the_chain_window_is_full()
    {
        using var desk = Desk.Create(chainCallsPerRound: 4);
        await desk.SeedAsync();
        var recorder = desk.StockRecorder();
        var late = new DhanStockRoundPlan(3, DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow.AddSeconds(30));

        var round = await recorder.RecordRoundAsync(late, default);
        Assert.Empty(desk.Dhan.Calls());
        Assert.Equal("no room left in the round by the time the index chains were done", round.Skipped);

        for (int i = 0; i < 10; i++) desk.Gate.ChainCalls.Record();
        round = await recorder.RecordRoundAsync(new DhanStockRoundPlan(3, DateTime.UtcNow.AddSeconds(30), DateTime.UtcNow.AddSeconds(50)), default);
        Assert.Empty(desk.Dhan.Calls());
        Assert.Empty(round.Outcomes);

        desk.Sessions.Open = false;
        round = await recorder.RecordRoundAsync(new DhanStockRoundPlan(3, DateTime.UtcNow.AddSeconds(30), DateTime.UtcNow.AddSeconds(50)), default);
        Assert.Equal("NSE F&O is closed", round.Skipped);
    }

    // ------------------------------------------------------------ minute bars after the close

    private static readonly DateOnly BarDay = new(2026, 12, 2);

    /// <summary>When 2 Dec 2026's bars were due: the 15:30 close and the 20 minutes after it.</summary>
    private static readonly DateTime BarsDue = Ist(BarDay, 15, 50);

    [Fact]
    public void A_contracts_day_is_asked_for_in_whole_dates_with_open_interest()
    {
        var request = JsonSerializer.SerializeToElement(DhanContractBars.Request(new DhanInstrument("NSE_FNO", 132712, "OPTSTK"), BarDay));

        Assert.Equal("132712", request.GetProperty("securityId").GetString());
        Assert.Equal("NSE_FNO", request.GetProperty("exchangeSegment").GetString());
        Assert.Equal("OPTSTK", request.GetProperty("instrument").GetString());
        Assert.Equal("1", request.GetProperty("interval").GetString());
        Assert.True(request.GetProperty("oi").GetBoolean());
        // Dhan reads only the date part, and toDate is exclusive (3 Dec 2026).
        Assert.Equal("2026-12-02", request.GetProperty("fromDate").GetString());
        Assert.Equal("2026-12-03", request.GetProperty("toDate").GetString());
    }

    [Fact]
    public void A_contracts_bars_are_kept_for_the_day_asked_with_zero_open_interest_read_as_unknown()
    {
        var contract = Contract("NSE:RELIANCE26DEC1350CE", 132712);
        using var answer = JsonDocument.Parse(BarsBody(
            (Ist(BarDay, 9, 15), 48.1m, 900, 11121000),
            (Ist(BarDay, 9, 16), 46.8m, 1200, 0),
            (Ist(BarDay.AddDays(1), 9, 15), 50m, 10, 1)));

        var bars = DhanContractBars.Parse(answer.RootElement, contract, BarDay);

        Assert.Equal(2, bars.Count);
        Assert.Equal(Ist(BarDay, 9, 15), bars[0].BarStartUtc);
        Assert.Equal(("NSE:RELIANCE26DEC1350CE", "RELIANCE", "CE", 1350m, "1m"), (bars[0].Symbol, bars[0].Underlying, bars[0].OptionType, bars[0].Strike, bars[0].Resolution));
        Assert.Equal((48.1m, 900L, 11121000L), (bars[0].Close, bars[0].Volume, bars[0].OpenInterest!.Value));
        Assert.Null(bars[1].OpenInterest);
        Assert.Equal("dhan", bars[1].SourceKey);
    }

    [Fact]
    public void The_pull_waits_for_the_close_and_runs_until_the_next_session_is_near()
    {
        var none = new HashSet<DateOnly>();
        var after = TimeSpan.FromMinutes(20);

        // Monday 7 Dec 2026, the first day of the 15:45 derivatives close: not at 16:00, at 16:06.
        Assert.Empty(DhanStockBarSchedule.Plan(At(7, 16, 0), Nse, after, 5, none).Days);
        var plan = DhanStockBarSchedule.Plan(At(7, 16, 6), Nse, after, 5, none);
        Assert.Equal(new[] { Dec(7), Dec(4), Dec(3), Dec(2), Dec(1) }, plan.Days);
        Assert.Equal(At(8, 8, 30), plan.UntilUtc);

        // Friday 4 Dec closed at 15:30: from 15:50, and it may run until Monday's quiet time.
        // Five trading days back from the 4th reach Monday 30 Nov; the 1st to the 3rd are done.
        plan = DhanStockBarSchedule.Plan(At(4, 15, 50), Nse, after, 5, new HashSet<DateOnly> { Dec(3), Dec(2), Dec(1) });
        Assert.Equal(new[] { Dec(4), new DateOnly(2026, 11, 30) }, plan.Days);
        Assert.Equal(At(7, 8, 30), plan.UntilUtc);

        // Before the open: yesterday's, until 08:30; from 08:30 nothing.
        Assert.Equal(new[] { Dec(7) }, DhanStockBarSchedule.Plan(At(8, 7, 0), Nse, after, 1, none).Days);
        Assert.Empty(DhanStockBarSchedule.Plan(At(8, 8, 40), Nse, after, 5, none).Days);
        Assert.Empty(DhanStockBarSchedule.Plan(At(8, 12, 0), Nse, after, 5, none).Days);

        // Christmas is a holiday: on it, the 24th is pulled, and the next quiet time is Monday's.
        plan = DhanStockBarSchedule.Plan(At(25, 10, 0), Nse, after, 2, none);
        Assert.Equal(new[] { Dec(24), Dec(23) }, plan.Days);
        Assert.Equal(At(28, 8, 30), plan.UntilUtc);

        // A day's bars are due at its close plus the wait, the moment the plan first takes it.
        Assert.Equal(At(7, 16, 5), DhanStockBarSchedule.DueUtc(Nse(Dec(7)), after));
        Assert.Equal(BarsDue, DhanStockBarSchedule.DueUtc(Nse(BarDay), after));
    }

    [Fact]
    public async Task The_pull_asks_for_each_recorded_stock_contract_once_and_stores_its_minutes()
    {
        await using var db = Db();
        db.Instruments.Add(Future("RELIANCE", new DateOnly(2026, 12, 29)));
        db.Instruments.Add(new Instrument { Symbol = "NSE:NIFTYFUT", Exchange = "NSE", Segment = "FO", InstrumentType = "FUT", Underlying = "NIFTY", ExpiryDate = new DateOnly(2026, 12, 29), IsEnabled = true });
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1350CE", 1350m, "CE", Ist(BarDay, 10, 0));
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1350CE", 1350m, "CE", Ist(BarDay, 13, 0));
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1350PE", 1350m, "PE", Ist(BarDay, 10, 0));
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1360CE", 1360m, "CE", Ist(BarDay, 10, 0));   // no Dhan id
        Snapshot(db, "NIFTY", "NSE:NIFTY26D0824000CE", 24000m, "CE", Ist(BarDay, 10, 0));        // an index: not a stock
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1370CE", 1370m, "CE", Ist(BarDay.AddDays(-1), 10, 0)); // another day
        foreach (var (symbol, id) in new[] { ("NSE:RELIANCE26DEC1350CE", 132712L), ("NSE:RELIANCE26DEC1350PE", 132713L), ("NSE:NIFTY26D0824000CE", 42528L), ("NSE:RELIANCE26DEC1370CE", 132799L) })
            db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = "dhan", CanonicalSymbol = symbol, VendorSymbol = $"NSE_FNO:{id}:OPTSTK" });
        await db.SaveChangesAsync();

        var dhan = new FakeDhan
        {
            Bars =
            {
                [132712] = BarsBody((Ist(BarDay, 9, 15), 48.1m, 900, 11121000), (Ist(BarDay, 9, 16), 46.8m, 1200, 11124500)),
                [132713] = BarsBody((Ist(BarDay, 9, 15), 30.2m, 500, 5195000)),
            },
        };
        var puller = Puller(db, dhan, out _);

        var report = await puller.PullAsync(BarDay, BarsDue, DateTime.MaxValue, default);

        Assert.True(report.Finished);
        Assert.Equal((2, 1, 0, 2, 3L), (report.Contracts, report.WithoutId, report.AlreadyStored, report.Pulled, report.Rows));
        Assert.Equal(new[] { "132712", "132713" }, dhan.Requests.Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("securityId").GetString()).Order());
        Assert.Equal(3, await db.OptionContractBars.CountAsync());
        var minute = Ist(BarDay, 9, 16);
        Assert.Equal(11124500L, (await db.OptionContractBars.SingleAsync(b => b.Symbol == "NSE:RELIANCE26DEC1350CE" && b.BarStartUtc == minute)).OpenInterest);

        // Run again: everything is stored, nothing is asked.
        dhan.Requests.Clear();
        report = await puller.PullAsync(BarDay, BarsDue, DateTime.MaxValue, default);
        Assert.Equal((2, 0, 0L), (report.AlreadyStored, report.Pulled, report.Rows));
        Assert.Empty(dhan.Requests);
    }

    [Fact]
    public async Task The_pull_waits_out_a_refusal_and_stops_at_the_quota_or_the_next_session()
    {
        await using var db = Db();
        db.Instruments.Add(Future("RELIANCE", new DateOnly(2026, 12, 29)));
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1350CE", 1350m, "CE", Ist(BarDay, 10, 0));
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1350PE", 1350m, "PE", Ist(BarDay, 10, 0));
        db.InstrumentVendorSymbols.AddRange(
            new InstrumentVendorSymbol { ProviderKey = "dhan", CanonicalSymbol = "NSE:RELIANCE26DEC1350CE", VendorSymbol = "NSE_FNO:132712:OPTSTK" },
            new InstrumentVendorSymbol { ProviderKey = "dhan", CanonicalSymbol = "NSE:RELIANCE26DEC1350PE", VendorSymbol = "NSE_FNO:132713:OPTSTK" });
        await db.SaveChangesAsync();
        var dhan = new FakeDhan { RefuseBarsTimes = 1, Bars = { [132712] = BarsBody((Ist(BarDay, 9, 15), 48.1m, 900, 1)) } };

        // Too many requests once, then answered: retried, not failed.
        var report = await Puller(db, dhan, out _).PullAsync(BarDay, BarsDue, DateTime.MaxValue, default);
        Assert.Equal((2, 1, 0, 1), (report.Pulled, report.Retries, report.Failed, report.Empty));

        // The day's quota (as this process counts it) or the next session's quiet time stops it, and says why.
        db.OptionContractBars.RemoveRange(await db.OptionContractBars.ToListAsync());
        await db.SaveChangesAsync();
        var quota = await Puller(db, dhan, out _, requestsPerDay: 1).PullAsync(BarDay, BarsDue, DateTime.MaxValue, default);
        Assert.False(quota.Finished);
        Assert.Contains("quota", quota.StoppedBecause);
        var quiet = await Puller(db, dhan, out _).PullAsync(BarDay, BarsDue, DateTime.UtcNow.AddSeconds(-1), default);
        Assert.Contains("next session", quiet.StoppedBecause);
        Assert.Equal(0, quiet.Pulled);
    }

    [Fact]
    public async Task A_contract_dhan_answered_with_no_bars_is_not_asked_again_after_a_restart()
    {
        await using var db = Db();
        await RelianceCallAndPutAsync(db);
        // The call traded; the put did not (about 1,800 contracts a day answer like this).
        var dhan = new FakeDhan { Bars = { [132712] = BarsBody((Ist(BarDay, 9, 15), 48.1m, 900, 1)) } };

        var first = await Puller(db, dhan, out _).PullAsync(BarDay, BarsDue, DateTime.MaxValue, default);
        Assert.Equal((2, 1, 0), (first.Pulled, first.Empty, first.KnownEmpty));
        var kept = await db.DhanEmptyAnswers.SingleAsync();
        Assert.Equal((DhanEmptyAnswerLog.StockOptionBars, BarDay, "NSE:RELIANCE26DEC1350PE"), (kept.Job, kept.Day, kept.Key));
        Assert.True(kept.AskedUtc >= BarsDue);

        // A restart: a new puller and a new state, so the day is not done in memory; the database is the same.
        dhan.Requests.Clear();
        var again = await Puller(db, dhan, out _).PullAsync(BarDay, BarsDue, DateTime.MaxValue, default);
        Assert.True(again.Finished);
        Assert.Equal((2, 1, 1, 0), (again.Contracts, again.AlreadyStored, again.KnownEmpty, again.Pulled));
        Assert.Empty(dhan.Requests);

        // The answer was for that day only: the next day the put is asked again.
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1350PE", 1350m, "PE", Ist(BarDay.AddDays(1), 10, 0));
        await db.SaveChangesAsync();
        var nextDay = await Puller(db, dhan, out _).PullAsync(BarDay.AddDays(1), BarsDue.AddDays(1), DateTime.MaxValue, default);
        Assert.Equal((1, 0, 1), (nextDay.Pulled, nextDay.KnownEmpty, nextDay.Empty));
    }

    [Fact]
    public async Task An_empty_answer_from_before_the_days_bars_were_due_is_asked_again()
    {
        await using var db = Db();
        await RelianceCallAndPutAsync(db);
        // Both answered nothing at 15:40, ten minutes before the day's bars were due:
        // kept when the wait after the close was shorter, or the close was moved.
        foreach (var symbol in new[] { "NSE:RELIANCE26DEC1350CE", "NSE:RELIANCE26DEC1350PE" })
            db.DhanEmptyAnswers.Add(new DhanEmptyAnswer { Job = DhanEmptyAnswerLog.StockOptionBars, Day = BarDay, Key = symbol, AskedUtc = Ist(BarDay, 15, 40) });
        await db.SaveChangesAsync();
        // Dhan has the call's minutes now; the put still answers nothing.
        var dhan = new FakeDhan { Bars = { [132712] = BarsBody((Ist(BarDay, 9, 15), 48.1m, 900, 1)) } };

        var report = await Puller(db, dhan, out _).PullAsync(BarDay, BarsDue, DateTime.MaxValue, default);

        Assert.Equal((0, 2, 1, 1L), (report.KnownEmpty, report.Pulled, report.Empty, report.Rows));
        Assert.Equal("NSE:RELIANCE26DEC1350CE", (await db.OptionContractBars.SingleAsync()).Symbol);

        // The put's answer is final now: it took this pull's time, which is after the day was due.
        var put = await db.DhanEmptyAnswers.AsNoTracking().SingleAsync(e => e.Key == "NSE:RELIANCE26DEC1350PE");
        Assert.True(put.AskedUtc >= BarsDue);
        dhan.Requests.Clear();
        var again = await Puller(db, dhan, out _).PullAsync(BarDay, BarsDue, DateTime.MaxValue, default);
        Assert.Equal((1, 1, 0), (again.AlreadyStored, again.KnownEmpty, again.Pulled));
        Assert.Empty(dhan.Requests);
    }

    [Fact]
    public void A_pull_that_could_not_run_waits_like_one_that_stopped_short()
    {
        var state = new DhanStockBarState();
        var now = Ist(BarDay, 17, 8);
        state.Progress(new DhanBarPullReport(BarDay, 10, 0, 0, 0, 3, 0, 0, 0, 0, null, TimeSpan.FromMinutes(1)));

        state.Failed(now, TimeSpan.FromMinutes(30));

        Assert.Null(state.Running);
        Assert.Equal(now.AddMinutes(30), state.RetryAfterUtc);
        Assert.DoesNotContain(BarDay, state.Done);
    }

    // ------------------------------------------------------------ wiring

    [Fact]
    public void The_stock_chains_resolve_from_the_registrations_are_off_by_default_and_the_env_flag_turns_them_on()
    {
        ServiceCollection? registered = null;
        IServiceProvider Build(Dictionary<string, string?> extra)
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:TradingDb"] = "Host=localhost;Database=test;Username=test;Password=test",
                ["ConnectionStrings:Redis"] = "localhost:6379",
            };
            foreach (var (k, v) in extra) values[k] = v;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection();
            services.AddSingleton<IHostEnvironment>(new Env());   // the API host adds it; the chain service's expiry calendar reads it
            services.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            registered = services;
            return services.BuildServiceProvider(validateScopes: true);
        }

        var off = Build(new());
        Assert.Contains(registered!, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(DhanStockOptionBarWorker));
        using (var scope = off.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<DhanStockChainRecorder>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<DhanStockOptionBarPuller>());
            Assert.False(scope.ServiceProvider.GetRequiredService<DhanStockChainState>().Enabled);
            var settings = scope.ServiceProvider.GetRequiredService<IOptions<DhanSettings>>().Value;
            Assert.Equal((10, true, 20, 5, 100_000), (settings.StockChains.StrikesEachSide, settings.StockChains.PullBars,
                settings.StockChains.BarsAfterCloseMinutes, settings.StockChains.BarsCatchUpDays, settings.DataRequestsPerDay));
            var gate = off.GetRequiredService<DhanRateGate>();
            Assert.Equal((10, TimeSpan.FromSeconds(60)), (gate.ChainCalls.Limit, gate.ChainCalls.Span));
        }

        var on =Build(new() { ["DHAN_STOCK_CHAINS_ENABLED"] = "true", ["Dhan:ChainPoller:ChainWindowSeconds"] = "45" });
        Assert.True(on.GetRequiredService<DhanStockChainState>().Enabled);
        Assert.Equal(TimeSpan.FromSeconds(45), on.GetRequiredService<DhanRateGate>().ChainCalls.Span);

        // appsettings wins over the .env fallback, as for every other Dhan switch.
        var pinned = Build(new() { ["DHAN_STOCK_CHAINS_ENABLED"] = "true", ["Dhan:StockChains:Enabled"] = "false" });
        Assert.False(pinned.GetRequiredService<DhanStockChainState>().Enabled);
    }

    // ------------------------------------------------------------ plumbing

    private static TradingDbContext Db(string? name = null) =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(name ?? $"dhan-stocks-{Guid.NewGuid():N}").Options);

    private static DhanRateGate Gate() => new(new Dictionary<DhanRateClass, TimeSpan>
    {
        [DhanRateClass.Data] = TimeSpan.Zero,
        [DhanRateClass.Quote] = TimeSpan.Zero,
        [DhanRateClass.OptionChain] = TimeSpan.FromMilliseconds(5),
    });

    private static DhanApiClient Api(FakeDhan dhan, DhanRateGate gate) => new(
        Options.Create(new DhanSettings { AccessToken = "token" }), new Credentials(),
        RecapClockTests.Inert<IBrokerSessionStore>.Create(), new PortfolioTestKit.Factory(dhan), gate, NullLogger<DhanApiClient>.Instance);

    private static DhanChainRecorder ChainRecorder(TradingDbContext db, FakeDhan dhan, DhanRateGate gate)
    {
        var api = Api(dhan, gate);
        var state = new DhanChainPollerState(Options.Create(new DhanSettings()),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<DhanChainPollerState>.Instance);
        return new DhanChainRecorder(new DhanOptionChainClient(api, NullLogger<DhanOptionChainClient>.Instance), api,
            new OptionChainService(db), db, new Sessions(), state, NullLogger<DhanChainRecorder>.Instance);
    }

    private static DhanStockOptionBarPuller Puller(TradingDbContext db, FakeDhan dhan, out DhanRateGate gate, int requestsPerDay = 100_000)
    {
        gate = Gate();
        return new DhanStockOptionBarPuller(Api(dhan, gate), db, gate, new DhanStockBarState(),
            new PortfolioTestKit.Monitor<DhanSettings>(new DhanSettings { DataRequestsPerDay = requestsPerDay }),
            NullLogger<DhanStockOptionBarPuller>.Instance)
        {
            Backoff = [TimeSpan.Zero, TimeSpan.Zero],
        };
    }

    private static DhanStockUnderlying Stock(string name) => new(name, new DhanInstrument("NSE_EQ", name.Length, "EQUITY"), new DateOnly(2026, 12, 29));

    private static DhanOptionContract Contract(string symbol, long id) =>
        new(symbol, "RELIANCE", new DateOnly(2026, 12, 29), 1350m, symbol.EndsWith("PE") ? "PE" : "CE", new DhanInstrument("NSE_FNO", id, "OPTSTK"));

    private static DhanChainSide Side() => new(0, 1m, null, null, null, null, null, null, 1, null, null, null, null, null);

    private static Instrument Future(string underlying, DateOnly expiry) => new()
    {
        Symbol = $"NSE:{underlying}{expiry:yyMMdd}FUT", Exchange = "NSE", Segment = "FO", InstrumentType = "FUT",
        Underlying = underlying, ExpiryDate = expiry, IsEnabled = true,
    };

    private static Instrument Option(string underlying, DateOnly expiry, decimal strike, string type) => new()
    {
        Symbol = $"NSE:{underlying}{expiry:yyMMdd}{strike:0}{type}", Exchange = "NSE", Segment = "FO", InstrumentType = type, OptionType = type,
        Underlying = underlying, ExpiryDate = expiry, StrikePrice = strike, IsEnabled = true,
    };

    /// <summary>A stock with a future, CE and PE at each strike, and its cash instrument mapped to a Dhan id.</summary>
    private static void AddStock(TradingDbContext db, string name, long dhanId, DateOnly expiry, params decimal[] strikes)
    {
        db.Instruments.Add(Future(name, expiry));
        foreach (var strike in strikes)
        {
            db.Instruments.Add(Option(name, expiry, strike, "CE"));
            db.Instruments.Add(Option(name, expiry, strike, "PE"));
        }
        db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = "dhan", CanonicalSymbol = $"NSE:{name}-EQ", VendorSymbol = $"NSE_EQ:{dhanId}:EQUITY" });
    }

    /// <summary>RELIANCE's 29 Dec 1350 call (Dhan id 132712) and put (132713), recorded in the chain on <see cref="BarDay"/>.</summary>
    private static async Task RelianceCallAndPutAsync(TradingDbContext db)
    {
        db.Instruments.Add(Future("RELIANCE", new DateOnly(2026, 12, 29)));
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1350CE", 1350m, "CE", Ist(BarDay, 10, 0));
        Snapshot(db, "RELIANCE", "NSE:RELIANCE26DEC1350PE", 1350m, "PE", Ist(BarDay, 10, 0));
        db.InstrumentVendorSymbols.AddRange(
            new InstrumentVendorSymbol { ProviderKey = "dhan", CanonicalSymbol = "NSE:RELIANCE26DEC1350CE", VendorSymbol = "NSE_FNO:132712:OPTSTK" },
            new InstrumentVendorSymbol { ProviderKey = "dhan", CanonicalSymbol = "NSE:RELIANCE26DEC1350PE", VendorSymbol = "NSE_FNO:132713:OPTSTK" });
        await db.SaveChangesAsync();
    }

    private static void Snapshot(TradingDbContext db, string underlying, string symbol, decimal strike, string type, DateTime capturedUtc) =>
        db.OptionChainSnapshots.Add(new OptionChainSnapshot
        {
            Underlying = underlying, ExpiryDate = new DateOnly(2026, 12, 29), StrikePrice = strike, OptionType = type, Symbol = symbol,
            CapturedUtc = capturedUtc, SpotPrice = 1349m, SourceKey = "dhan",
        });

    /// <summary>Dhan's chain answer, every strike alike, as 3 Dec 2026's RELIANCE answer was shaped.</summary>
    private static string StockChainBody(decimal spot, params decimal[] strikes)
    {
        const string sides = """
            {"ce":{"last_price":10,"oi":1000,"previous_oi":900,"volume":50,"implied_volatility":22.7,
              "greeks":{"delta":0.55,"theta":-0.8,"gamma":0.004,"vega":1.4},"top_bid_price":9.9,"top_ask_price":10.1,"security_id":1},
             "pe":{"last_price":9,"oi":800,"previous_oi":700,"volume":40,"implied_volatility":26.2,"security_id":2}}
            """;
        var ladder = string.Join(",", strikes.Select(k => $"\"{k.ToString("0.000000", CultureInfo.InvariantCulture)}\":{sides}"));
        return "{\"data\":{\"last_price\":" + spot.ToString(CultureInfo.InvariantCulture) + ",\"oc\":{" + ladder + "}},\"status\":\"success\"}";
    }

    private static string BarsBody(params (DateTime Utc, decimal Close, long Volume, long Oi)[] bars) => JsonSerializer.Serialize(new
    {
        open = bars.Select(b => b.Close),
        high = bars.Select(b => b.Close),
        low = bars.Select(b => b.Close),
        close = bars.Select(b => b.Close),
        volume = bars.Select(b => b.Volume),
        timestamp = bars.Select(b => new DateTimeOffset(b.Utc).ToUnixTimeSeconds()),
        open_interest = bars.Select(b => b.Oi),
    });

    private static DateTime Ist(DateOnly day, int hour, int minute) =>
        DateTime.SpecifyKind(IstTime.FromIst(day.ToDateTime(new TimeOnly(hour, minute))), DateTimeKind.Utc);

    private static DateOnly Dec(int day) => new(2026, 12, day);

    private static DateTime At(int day, int hour, int minute) => Ist(Dec(day), hour, minute);

    /// <summary>NSE F&amp;O sessions of December 2026: weekdays, Christmas a holiday, the 15:45 close from 7 Dec.</summary>
    private static DhanSessionDay Nse(DateOnly day) => new(
        day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && day != Dec(25),
        Ist(day, 9, 15),
        DateTime.SpecifyKind(IstTime.FromIst(day.ToDateTime(EquityMarketHours.DerivativesCloseOn(day))), DateTimeKind.Utc));

    /// <summary>
    /// A desk in miniature: NIFTY as the one index chain, four F&amp;O stocks
    /// (STKA–STKD, Dhan ids 101–104), the poller with stock chains on, and a
    /// Dhan that answers each by its id.
    /// </summary>
    private sealed class Desk : IDisposable
    {
        private readonly ServiceProvider _provider;

        private Desk(ServiceProvider provider, FakeDhan dhan, DhanRateGate gate, Sessions sessions, DhanChainPoller poller, DateOnly stockExpiry)
        {
            _provider = provider;
            Dhan = dhan;
            Gate = gate;
            Sessions = sessions;
            Poller = poller;
            StockExpiry = stockExpiry;
        }

        public FakeDhan Dhan { get; }
        public DhanRateGate Gate { get; }
        public Sessions Sessions { get; }
        public DhanChainPoller Poller { get; }
        public DateOnly StockExpiry { get; }
        public DhanChainPollerState Index => _provider.GetRequiredService<DhanChainPollerState>();

        public static Desk Create(int chainCallsPerRound)
        {
            var settings = new DhanSettings
            {
                AccessToken = "token",
                ChainPoller = { Enabled = true, Underlyings = "NIFTY", LaterExpiryUnderlyings = "", ChainCallsPerRound = chainCallsPerRound },
                StockChains = { Enabled = true, StrikesEachSide = 1 },
            };
            var dhan = new FakeDhan { StockChain = StockChainBody(101m, 90m, 100m, 110m) };
            var gate = Gate();
            var sessions = new Sessions();
            string name = $"dhan-desk-{Guid.NewGuid():N}";

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<TradingDbContext>(o => o.UseInMemoryDatabase(name));
            services.AddSingleton(Options.Create(settings));
            services.AddSingleton<IOptionsMonitor<DhanSettings>>(new PortfolioTestKit.Monitor<DhanSettings>(settings));
            services.AddSingleton<IBrokerCredentialsProvider>(new Credentials());
            services.AddSingleton(RecapClockTests.Inert<IBrokerSessionStore>.Create());
            services.AddSingleton<IHttpClientFactory>(new PortfolioTestKit.Factory(dhan));
            services.AddSingleton(gate);
            services.AddSingleton<IMarketSessionService>(sessions);
            services.AddScoped<DhanApiClient>();
            services.AddScoped<DhanOptionChainClient>();
            services.AddScoped(sp => new OptionChainService(sp.GetRequiredService<TradingDbContext>()));
            services.AddSingleton<DhanChainPollerState>();
            services.AddScoped<DhanChainRecorder>();
            services.AddSingleton<DhanStockChainState>();
            services.AddScoped<DhanStockChainRecorder>();
            var provider = services.BuildServiceProvider();

            var poller = new DhanChainPoller(provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<DhanChainPollerState>(),
                sessions, Options.Create(settings), NullLogger<DhanChainPoller>.Instance, stocks: provider.GetRequiredService<DhanStockChainState>());
            return new Desk(provider, dhan, gate, sessions, poller, IstTime.DateOf(DateTime.UtcNow).AddDays(20));
        }

        public async Task SeedAsync() => await WithDbAsync(async db =>
        {
            var today = IstTime.DateOf(DateTime.UtcNow);
            db.Instruments.AddRange(
                new Instrument { Symbol = "NSE:NIFTYTESTCE", Exchange = "NSE", Segment = "FO", InstrumentType = "CE", OptionType = "CE", Underlying = "NIFTY", ExpiryDate = today.AddDays(1), StrikePrice = 24000m, IsEnabled = true },
                new Instrument { Symbol = "NSE:NIFTYTESTPE", Exchange = "NSE", Segment = "FO", InstrumentType = "PE", OptionType = "PE", Underlying = "NIFTY", ExpiryDate = today.AddDays(1), StrikePrice = 24000m, IsEnabled = true });
            Dhan.IndexExpiry = today.AddDays(1);
            foreach (var (stock, id) in new[] { ("STKA", 101L), ("STKB", 102L), ("STKC", 103L), ("STKD", 104L) })
                AddStock(db, stock, id, StockExpiry, 90m, 100m, 110m);
            await db.SaveChangesAsync();
        });

        public async Task WithDbAsync(Func<TradingDbContext, Task> work)
        {
            using var scope = _provider.CreateScope();
            await work(scope.ServiceProvider.GetRequiredService<TradingDbContext>());
        }

        public DhanStockChainRecorder StockRecorder() => _provider.CreateScope().ServiceProvider.GetRequiredService<DhanStockChainRecorder>();

        public void Dispose() => _provider.Dispose();
    }

    /// <summary>
    /// Dhan, answering by path and, for chains, by the underlying's id: 13 is NIFTY,
    /// anything else a stock. Ids in <see cref="RefuseScrips"/> get the 429 / 805
    /// that the eleventh chain got on 3 Dec 2026.
    /// </summary>
    private sealed class FakeDhan : HttpMessageHandler
    {
        private const string TooMany = """{"data":{"805":"Too many requests. Further requests may result in the user being blocked."},"status":"failed"}""";

        public List<(string Path, string Body)> Requests { get; } = new();
        public HashSet<long> RefuseScrips { get; } = new();
        public Dictionary<long, string> Bars { get; } = new();
        public int RefuseBarsTimes { get; set; }
        public DateOnly IndexExpiry { get; set; } = new(2026, 12, 8);
        public string StockChain { get; set; } = """{"data":{"last_price":0,"oc":{}},"status":"success"}""";

        /// <summary>"list 13", "chain 101": the chain calls in the order they were sent.</summary>
        public IReadOnlyList<string> Calls() => Requests
            .Where(r => r.Path.StartsWith("/optionchain", StringComparison.Ordinal))
            .Select(r => $"{(r.Path.EndsWith("expirylist", StringComparison.Ordinal) ? "list" : "chain")} {JsonDocument.Parse(r.Body).RootElement.GetProperty("UnderlyingScrip").GetInt64()}")
            .ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath.Replace("/v2", string.Empty, StringComparison.Ordinal);
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add((path, body));

            if (path == "/optionchain/expirylist")
                return Answer(HttpStatusCode.OK, $$"""{"data":["{{IndexExpiry:yyyy-MM-dd}}"],"status":"success"}""");

            if (path == "/optionchain")
            {
                long scrip = JsonDocument.Parse(body).RootElement.GetProperty("UnderlyingScrip").GetInt64();
                if (RefuseScrips.Contains(scrip)) return Answer((HttpStatusCode)429, TooMany);
                return Answer(HttpStatusCode.OK, scrip == 13
                    ? """{"data":{"last_price":24010.5,"oc":{"24000.000000":{"ce":{"last_price":120,"oi":5000,"security_id":1},"pe":{"last_price":95,"oi":7000,"security_id":2}}}},"status":"success"}"""
                    : StockChain);
            }

            if (path == "/charts/intraday")
            {
                if (RefuseBarsTimes > 0)
                {
                    RefuseBarsTimes--;
                    return Answer((HttpStatusCode)429, TooMany);
                }
                long id = long.Parse(JsonDocument.Parse(body).RootElement.GetProperty("securityId").GetString()!);
                return Answer(HttpStatusCode.OK, Bars.TryGetValue(id, out var bars) ? bars : """{"open":[],"high":[],"low":[],"close":[],"volume":[],"timestamp":[],"open_interest":[]}""");
            }

            return Answer(HttpStatusCode.NotFound, "{}");
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class Credentials : IBrokerCredentialsProvider
    {
        public Task<BrokerCredentials> GetAsync(string providerKey, long? brokerAccountId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new BrokerCredentials("1100000001", string.Empty, string.Empty, null, "test", null, null));

        public Task SaveAsync(string providerKey, string clientId, string secretKey, string redirectUri, string updatedBy,
            string? tradingPin = null, long? brokerAccountId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "AlgoTrading.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Sessions : IMarketSessionService
    {
        public bool Open { get; set; } = true;
        public MarketSessionInfo GetSessionInfo(DateTime utcNow, string exchange, string segment) => throw new NotSupportedException();
        public bool IsMarketOpen(DateTime utcNow, string exchange, string segment) => Open;
        public DateTime GetNextMarketOpenUtc(DateTime utcNow, string exchange, string segment) => throw new NotSupportedException();
    }
}
