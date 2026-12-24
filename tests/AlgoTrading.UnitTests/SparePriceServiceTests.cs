using System.Text.Json;
using AlgoTrading.Api.Configuration;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.SparePrices;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Providers;
using AlgoTrading.Contracts.LiveData;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Domain.ValueObjects;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Upstox;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The backup price from Upstox (owner, 24 Dec 2026): with a position open and the feed silent for 30 s, its index and
/// contract come from Upstox, for exits only, until the feed is back. On 1 Dec the feed was gone for 53 minutes, and no
/// script's stop could run.
/// </summary>
public class SparePriceServiceTests
{
    private const string Nifty = "NSE:NIFTY50-INDEX";
    private const string Sensex = "BSE:SENSEX-INDEX";
    private const string Call = "NSE:NIFTY26DEC25300CE";
    private const string SensexPut = "BSE:SENSEX26DEC83000PE";
    private const string NiftyKey = "NSE_INDEX|Nifty 50";

    // Monday 28 Dec 2026, 11:00:00 IST.
    private static readonly DateTimeOffset Monday11 = new(2026, 12, 28, 5, 30, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ when it reads

    [Fact]
    public async Task With_the_feed_alive_upstox_is_never_asked()
    {
        var h = new Harness().Holding(Call);
        for (int i = 0; i < 60; i++)
        {
            h.Feed(Nifty, Call);
            await h.CheckAsync();
        }

        Assert.Empty(h.Source.Asked);
        Assert.Empty(h.Sink.Ticks);
        Assert.Empty(h.Notifier.Sent);
    }

    [Fact]
    public async Task With_no_position_open_a_silent_feed_is_left_to_the_failover()
    {
        var h = new Harness();
        h.Feed(Nifty, Call);
        await h.ChecksAsync(60);

        Assert.Empty(h.Source.Asked);
        Assert.Empty(h.Notifier.Sent);
    }

    [Fact]
    public async Task After_30_seconds_of_silence_the_index_and_the_contract_and_nothing_else_come_from_upstox()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call, Sensex, "NSE:NIFTY26DEC25400CE");

        await h.ChecksAsync(16);            // 0 to 30 s
        Assert.Empty(h.Source.Asked);

        await h.CheckAsync();               // 32 s: the first answer shows nothing about movement yet
        Assert.Single(h.Source.Asked);
        Assert.Empty(h.Sink.Ticks);

        await h.CheckAsync();
        Assert.Equal([Call, Nifty], h.Sink.Ticks.Select(t => t.Symbol).Order());
        Assert.All(h.Source.Asked, keys => Assert.Equal([h.Source.KeyOf(Call), NiftyKey], keys.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task The_tick_has_upstoxs_price_and_book_no_exchange_time_and_the_feeds_own_figures_of_the_day()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Call, volume: 1_234_500, openInterest: 900, high: 210m, low: 90m);
        h.Feed(Nifty);
        await h.ChecksAsync(18);

        var tick = h.Sink.Ticks.Last(t => t.Symbol == Call);
        Assert.Equal(h.Source.Price(Call), tick.LastTradedPrice);
        Assert.Equal((99.5m, 100.5m), (tick.BidPrice, tick.AskPrice));
        Assert.Null(tick.ExchangeTimestampUtc);
        Assert.Equal("upstox", tick.SourceKey);
        Assert.Equal((1_234_500L, 900L, 210m, 90m), (tick.Volume, tick.OpenInterest, tick.High, tick.Low));
        Assert.False(tick.IsReplay);
    }

    [Fact]
    public async Task One_quote_from_the_feed_ends_it()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(25);
        int asked = h.Source.Asked.Count;
        Assert.NotEmpty(h.Sink.Ticks);

        h.Feed(Nifty, Call);
        await h.ChecksAsync(14);
        Assert.Equal(asked, h.Source.Asked.Count);
    }

    [Fact]
    public async Task A_contract_that_is_quiet_on_its_own_is_read_alone_and_nobody_is_paged()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Call);
        for (int i = 0; i < 40; i++)
        {
            h.Feed(Nifty);
            await h.CheckAsync();
        }

        Assert.NotEmpty(h.Sink.Ticks);
        Assert.All(h.Sink.Ticks, t => Assert.Equal(Call, t.Symbol));
        Assert.Empty(h.Notifier.Sent);
    }

    [Fact]
    public async Task At_the_open_the_feed_gets_its_30_seconds_although_the_last_quote_is_from_friday()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call);
        h.Sessions.Closed.UnionWith(["NSE CM", "NSE FO"]);
        await h.ChecksAsync(100);
        Assert.Empty(h.Source.Asked);

        h.Sessions.Closed.Clear();
        await h.ChecksAsync(15);
        Assert.Empty(h.Source.Asked);
        await h.ChecksAsync(3);
        Assert.NotEmpty(h.Source.Asked);
    }

    [Fact]
    public async Task After_1530_the_contract_still_has_a_backup_and_the_index_which_has_stopped_does_not()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call);
        h.Sessions.Closed.Add("NSE CM");
        await h.ChecksAsync(30);

        Assert.NotEmpty(h.Sink.Ticks);
        Assert.All(h.Sink.Ticks, t => Assert.Equal(Call, t.Symbol));
        Assert.Empty(h.Notifier.Sent);
    }

    [Fact]
    public async Task A_restart_in_the_middle_goes_on_although_the_stored_price_is_its_own()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call, source: "upstox");
        await h.ChecksAsync(16);
        Assert.Empty(h.Source.Asked);
        await h.ChecksAsync(3);
        Assert.Equal(2, h.Sink.Ticks.Select(t => t.Symbol).Distinct().Count());
    }

    [Fact]
    public async Task Switched_off_it_does_nothing()
    {
        var h = new Harness(enabled: false).Holding(Call);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(40);
        Assert.Empty(h.Source.Asked);
        Assert.Empty(h.Notifier.Sent);
    }

    // ------------------------------------------------------------------ whose positions

    [Fact]
    public async Task Positions_at_upstox_and_todays_shadow_ones_count_and_old_shadow_other_modes_and_other_markets_do_not()
    {
        var h = new Harness();
        h.Run(1, "Replay");
        h.Paper(1, "NSE:NIFTY26DEC25100CE");
        h.Run(2, "LivePaper");
        h.Paper(2, "NSE:NIFTY26DEC25200CE", status: "Closed");
        h.Paper(2, "MCX:CRUDEOIL27JAN5600CE");
        h.Paper(2, "NSE:RELIANCE26DEC1500CE");
        h.Paper(2, "NSE:RELIANCE-EQ");
        h.Live("shadow", "NSE:NIFTY26DEC25500CE", new DateOnly(2026, 12, 24));
        await h.ChecksAsync(20);
        Assert.Empty(h.Source.Asked);

        h.Live("shadow", Call, new DateOnly(2026, 12, 28));
        h.Live(AlgoTrading.Api.Services.LiveTrading.UpstoxVenue.ModeName, SensexPut, new DateOnly(2026, 12, 24));
        await h.ChecksAsync(20);
        Assert.Equal([Sensex, SensexPut, Call, Nifty], h.Sink.Ticks.Select(t => t.Symbol).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_positions_are_asked_for_in_sql_postgres_understands()
    {
        // The other tests run on the in-memory provider, which accepts what PostgreSQL's would refuse to translate.
        using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql("Host=none").Options);
        Assert.Contains("GROUP BY", SparePriceService.HeldOnPaper(db).ToQueryString());
        Assert.Contains("live_positions", SparePriceService.HeldLive(db, new DateOnly(2026, 12, 28)).ToQueryString());
    }

    // ------------------------------------------------------------------ what it believes

    [Fact]
    public async Task A_price_that_never_moves_is_never_published_and_the_owner_is_told()
    {
        var h = new Harness().Holding(Call);
        h.Source.Still.UnionWith(["NSE", "BSE"]);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(40);

        Assert.NotEmpty(h.Source.Asked);
        Assert.Empty(h.Sink.Ticks);
        var (severity, title, message) = Assert.Single(h.Notifier.Sent);
        Assert.Equal(NotificationSeverity.Error, severity);
        Assert.Contains("NIFTY", title);
        Assert.Contains("not moving", message);
        Assert.Contains("11:00:00 IST", message);
    }

    [Fact]
    public async Task When_the_exchange_halts_its_last_price_is_published_for_20_seconds_and_no_longer()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(20);
        h.Source.Still.Add("NSE");
        h.Sink.Ticks.Clear();
        await h.ChecksAsync(60);

        Assert.InRange(h.Sink.Ticks.Count(t => t.Symbol == Nifty), 9, 11);
    }

    [Fact]
    public async Task One_exchange_moving_says_nothing_about_the_other()
    {
        var h = new Harness().Holding(Call, SensexPut);
        h.Source.Still.Add("BSE");
        h.Feed(Nifty, Call, Sensex, SensexPut);
        await h.ChecksAsync(30);

        Assert.Equal([Call, Nifty], h.Sink.Ticks.Select(t => t.Symbol).Distinct().Order());
    }

    // ------------------------------------------------------------------ when upstox cannot help

    [Fact]
    public async Task Without_a_sign_in_it_says_so_once_and_asks_every_ten_seconds()
    {
        var h = new Harness().Holding(Call);
        h.Source.Error = () => new UpstoxApiException("Upstox is not signed in today. Press Connect.", isAuthFailure: true);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(17);
        await h.Service.AlertsSent;
        var (severity, _, message) = Assert.Single(h.Notifier.Sent);
        Assert.Equal(NotificationSeverity.Error, severity);
        Assert.Contains("not signed in today", message);
        Assert.Contains("SL order at Upstox stays", message);

        await h.ChecksAsync(60);            // two more minutes
        Assert.Empty(h.Sink.Ticks);
        Assert.Single(h.Notifier.Sent);
        Assert.InRange(h.Source.Asked.Count, 12, 14);

        h.Source.Error = null;              // signed in: it takes over by itself, and says so
        await h.ChecksAsync(8);
        Assert.NotEmpty(h.Sink.Ticks);
        Assert.Equal(2, h.Notifier.Sent.Count);
        Assert.Contains("Backup price on", h.Notifier.Sent[1].Title);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("timeout")]
    [InlineData("garbage")]
    public async Task One_failed_read_leaves_no_gap_a_live_exit_would_notice_and_pages_nobody(string kind)
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(20);
        h.Source.Error = () => kind switch
        {
            "busy" => new UpstoxApiException("Too many requests.", "UDAPI10005"),
            "timeout" => new OperationCanceledException(),
            _ => new JsonException("bad"),
        };
        await h.CheckAsync();
        h.Source.Error = null;
        var last = h.Sink.LastUtc;
        await h.ChecksAsync(5);

        Assert.True(h.Sink.FirstAfter(last) - last < TimeSpan.FromSeconds(15));
        Assert.Contains("Backup price on", Assert.Single(h.Notifier.Sent).Title);
    }

    [Fact]
    public async Task A_contract_upstox_does_not_know_costs_neither_the_index_its_price_nor_a_call_each_time()
    {
        var h = new Harness().Holding(Call);
        h.Source.Unknown = h.Source.KeyOf(Call);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(25);

        Assert.All(h.Sink.Ticks, t => Assert.Equal(Nifty, t.Symbol));
        Assert.True(h.Sink.Ticks.Count > 5);
        Assert.Equal(2, h.Source.Asked.Count(keys => keys.Contains(h.Source.KeyOf(Call))));
    }

    [Fact]
    public async Task While_the_contract_is_being_looked_up_the_index_already_has_its_price()
    {
        var h = new Harness().Holding(Call);
        h.Source.LookUp = new TaskCompletionSource();
        h.Feed(Nifty, Call);
        await h.ChecksAsync(20, keysKnown: false);
        Assert.NotEmpty(h.Sink.Ticks);
        Assert.All(h.Sink.Ticks, t => Assert.Equal(Nifty, t.Symbol));

        h.Source.LookUp.SetResult();
        await h.Service.KeysLearned;
        await h.CheckAsync();
        Assert.Contains(h.Sink.Ticks, t => t.Symbol == Call);
    }

    [Fact]
    public async Task A_price_the_desk_cannot_store_is_reported_as_no_price()
    {
        var h = new Harness().Holding(Call);
        h.Sink.Error = new InvalidOperationException("no database");
        h.Feed(Nifty, Call);
        await h.ChecksAsync(40);
        var alert = Assert.Single(h.Notifier.Sent);
        Assert.Equal(NotificationSeverity.Error, alert.Severity);
        Assert.Contains("could not store", alert.Message);
    }

    // ------------------------------------------------------------------ what it says

    [Fact]
    public async Task One_alert_when_it_starts_and_one_when_the_feed_is_back()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(100);
        var on = Assert.Single(h.Notifier.Sent);
        Assert.Equal((NotificationSeverity.Warning, "Backup price on: NIFTY from Upstox"), (on.Severity, on.Title));
        Assert.Contains("The feed (dhan) has sent no NIFTY price since 11:00:00 IST", on.Message);
        Assert.Contains("scripts open nothing", on.Message);

        h.Feed(Nifty, Call);
        await h.CheckAsync();
        Assert.Equal(2, h.Notifier.Sent.Count);
        Assert.Equal((NotificationSeverity.Success, "The feed is back: NIFTY"), (h.Notifier.Sent[1].Severity, h.Notifier.Sent[1].Title));
    }

    [Fact]
    public async Task When_the_position_is_closed_it_does_not_claim_the_feed_is_back()
    {
        var h = new Harness().Holding(Call);
        h.Feed(Nifty, Call);
        await h.ChecksAsync(60);
        h.CloseAll();
        int asked = h.Source.Asked.Count;
        await h.ChecksAsync(20);

        Assert.Equal(asked, h.Source.Asked.Count);
        Assert.Equal(2, h.Notifier.Sent.Count);
        Assert.Equal(NotificationSeverity.Info, h.Notifier.Sent[1].Severity);
        Assert.DoesNotContain("back", h.Notifier.Sent[1].Title.Replace("backup", string.Empty));
    }

    [Fact]
    public async Task A_feed_that_comes_and_goes_sends_at_most_one_alert_a_minute()
    {
        var h = new Harness().Holding(Call);
        for (int i = 0; i < 15; i++)        // ten minutes of 40 s each
        {
            h.Feed(Nifty, Call);
            await h.ChecksAsync(20);
        }

        Assert.InRange(h.Notifier.Sent.Count, 2, 10);
    }

    [Fact]
    public async Task A_slow_telegram_does_not_hold_up_the_prices()
    {
        var h = new Harness().Holding(Call);
        h.Notifier.Hold = new TaskCompletionSource();
        h.Feed(Nifty, Call);
        await h.ChecksAsync(30, alertsSent: false).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(h.Sink.Ticks.Count > 10);
        h.Notifier.Hold.SetResult();
        await h.Service.AlertsSent;
        Assert.Single(h.Notifier.Sent);
    }

    // ------------------------------------------------------------------ who reads it

    [Fact]
    public void On_the_stream_it_is_marked_and_does_not_pass_for_the_feed()
    {
        var tick = new UpsertLiveTickRequest { Symbol = Nifty, LastTradedPrice = 25300.5m, SourceKey = "upstox" };
        var entry = DeskSparePriceSink.StreamEntry(tick, Monday11.UtcDateTime).ToDictionary(e => (string)e.Name!, e => (string)e.Value!);

        Assert.Equal(["dataType", "exchange", "payload", "symbol"], entry.Keys.Order());
        Assert.Equal(("NSE", Nifty, "symbolUpdate"), (entry["exchange"], entry["symbol"], entry["dataType"]));
        var payload = JsonDocument.Parse(entry["payload"]).RootElement;
        Assert.True(payload.GetProperty("isSpare").GetBoolean());
        Assert.False(payload.GetProperty("isReplay").GetBoolean());
        Assert.Equal(25300.5m, payload.GetProperty("lastTradedPrice").GetDecimal());
        Assert.Equal("2026-12-28T05:30:00.000+00:00", payload.GetProperty("receivedUtc").GetString());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("exchangeTimestampUtc").ValueKind);

        var newest = new Dictionary<string, FeedTick>();
        RedisFeedTickSource.Consider(newest, entry["exchange"], entry["symbol"], entry["payload"], Monday11.UtcDateTime);
        Assert.Empty(newest);
    }

    [Fact]
    public async Task In_the_tables_the_feeds_next_tick_is_taken_and_no_volume_is_invented()
    {
        using var db = Db(Guid.NewGuid().ToString());
        var at = new DateTime(2026, 12, 24, 6, 0, 0, DateTimeKind.Utc);
        var service = new LiveDataService(db, new NoCatalog(), new Sessions(), new Clock(new DateTimeOffset(at.AddMinutes(2))));
        UpsertLiveTickRequest Dhan(DateTime stamp, decimal price, long volume) => new()
            { Symbol = Call, LastTradedPrice = price, Volume = volume, ExchangeTimestampUtc = stamp, SourceKey = "dhan" };

        await service.AppendLiveTicksAsync([Dhan(at, 100m, 5_000)]);
        await service.AppendLiveTicksAsync([new() { Symbol = Call, LastTradedPrice = 104m, Volume = 5_000, SourceKey = "upstox" }]);
        var spare = db.LiveQuotesLatest.AsNoTracking().Single();
        Assert.Equal((104m, "upstox"), (spare.LastTradedPrice, spare.SourceKey));
        Assert.Equal("upstox", (await service.GetLatestQuoteAsync(Call))!.SourceKey);

        await service.AppendLiveTicksAsync([Dhan(at.AddSeconds(1), 103m, 5_065)]);
        var back = db.LiveQuotesLatest.AsNoTracking().Single();
        Assert.Equal((103m, "dhan"), (back.LastTradedPrice, back.SourceKey));
        Assert.Equal(65, db.LiveBars.AsNoTracking().Sum(b => b.VolumeDelta));
    }

    [Fact]
    public void Every_index_whose_options_the_desk_can_order_has_its_key_and_the_names_agree()
    {
        Assert.Equal(UpstoxInstruments.IndexUnderlyings.Order(), UpstoxIndices.All.Select(i => i.Underlying).Order());
        Assert.All(UpstoxIndices.All, i =>
        {
            Assert.Equal(i.Underlying, UnderlyingCatalog.UnderlyingForSpot(i.DeskSymbol));
            Assert.Equal(i.DeskSymbol[..3] + "_INDEX", i.InstrumentKey.Split('|')[0]);
            Assert.Same(i, UpstoxIndices.ByUnderlying(i.Underlying.ToLowerInvariant()));
            Assert.Same(i, UpstoxIndices.ByDeskSymbol(i.DeskSymbol));
        });
    }

    // ------------------------------------------------------------------ fakes

    private static TradingDbContext Db(string name) =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(name).Options);

    private sealed class Harness
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private bool _checked;

        public Harness(bool enabled = true)
        {
            Sink = new Sink(this);
            var services = new ServiceCollection().AddScoped(_ => Db(_name)).AddSingleton<ISystemNotifier>(Notifier).BuildServiceProvider();
            Service = new SparePriceService(new Options(new SparePriceOptions { Enabled = enabled }), Sessions, Source, Sink,
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SparePriceService>.Instance, Clock);
        }

        public Clock Clock { get; } = new(Monday11);
        public Sessions Sessions { get; } = new();
        public Source Source { get; } = new();
        public Sink Sink { get; }
        public Notifier Notifier { get; } = new();
        public SparePriceService Service { get; }

        public Harness Holding(params string[] symbols)
        {
            Run(763, "LivePaper");
            foreach (string symbol in symbols) Paper(763, symbol);
            return this;
        }

        public void Run(long id, string mode) => Save(db => db.SimulationRuns.Add(new SimulationRun { Id = id, Mode = mode, Status = "Running" }));

        public void Paper(long run, string symbol, string status = "Open") =>
            Save(db => db.PaperPositions.Add(new PaperPosition { SimulationRunId = run, Symbol = symbol, Status = status, Quantity = 130, Direction = "LONG" }));

        public void Live(string mode, string symbol, DateOnly day) =>
            Save(db => db.LivePositions.Add(new LivePosition { Mode = mode, Symbol = symbol, TradingDay = day, Quantity = 65, Status = "Open" }));

        public void CloseAll() => Save(db => { foreach (var p in db.PaperPositions) p.Status = "Closed"; });

        public void Feed(params string[] symbols)
        {
            foreach (string symbol in symbols) Quote(symbol, "dhan", null, null, null, null);
        }

        public void Feed(string first, string second, string source)
        {
            Quote(first, source, null, null, null, null);
            Quote(second, source, null, null, null, null);
        }

        public void Feed(string symbol, long volume, long openInterest, decimal high, decimal low) => Quote(symbol, "dhan", volume, openInterest, high, low);

        /// <summary>A stored quote of two seconds before the next check.</summary>
        private void Quote(string symbol, string source, long? volume, long? openInterest, decimal? high, decimal? low) => Save(db =>
        {
            var row = db.LiveQuotesLatest.FirstOrDefault(q => q.Symbol == symbol);
            if (row is null) db.LiveQuotesLatest.Add(row = new LiveQuoteLatest { Symbol = symbol });
            (row.SourceKey, row.UpdatedUtc, row.LastTradedPrice) = (source, Clock.Now.UtcDateTime.AddSeconds(_checked ? 0 : -2), 100m);
            (row.Volume, row.OpenInterest, row.High, row.Low) = (volume, openInterest, high, low);
        });

        /// <summary>What the desk stores of a published price.</summary>
        public void Stored(UpsertLiveTickRequest tick) => Save(db =>
        {
            var row = db.LiveQuotesLatest.FirstOrDefault(q => q.Symbol == tick.Symbol);
            if (row is null) db.LiveQuotesLatest.Add(row = new LiveQuoteLatest { Symbol = tick.Symbol });
            (row.SourceKey, row.UpdatedUtc, row.LastTradedPrice) = (tick.SourceKey!, Clock.Now.UtcDateTime, tick.LastTradedPrice);
        });

        private void Save(Action<TradingDbContext> change)
        {
            using var db = Db(_name);
            change(db);
            db.SaveChanges();
        }

        public Task CheckAsync() => ChecksAsync(1);

        public async Task ChecksAsync(int count, bool keysKnown = true, bool alertsSent = true)
        {
            for (int i = 0; i < count; i++)
            {
                if (_checked) Clock.Advance(2);
                _checked = true;
                await Service.CheckAsync(CancellationToken.None);
                if (keysKnown) await Service.KeysLearned;
                if (alertsSent) await Service.AlertsSent;
            }
        }
    }

    /// <summary>Upstox: every price moves at each read, unless its exchange stands still.</summary>
    private sealed class Source : ISparePriceSource
    {
        private int _reads;
        public List<IReadOnlyCollection<string>> Asked { get; } = [];
        public HashSet<string> Still { get; } = [];
        public Func<Exception>? Error { get; set; }
        public string? Unknown { get; set; }
        public TaskCompletionSource? LookUp { get; set; }
        private readonly Dictionary<string, decimal> _prices = [];

        public string KeyOf(string symbol) => (symbol.StartsWith("BSE") ? "BSE_FO|" : "NSE_FO|") + symbol[4..];
        public decimal Price(string symbol) => _prices[KeyOf(symbol)];

        public async Task<string?> ContractKeyAsync(string symbol, CancellationToken cancellationToken)
        {
            if (LookUp is not null) await LookUp.Task;
            return KeyOf(symbol);
        }

        public Task<IReadOnlyDictionary<string, UpstoxQuote>> QuotesAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
        {
            Asked.Add(keys);
            if (Error is not null) throw Error();
            if (Unknown is not null && keys.Contains(Unknown)) throw new UpstoxApiException("Invalid instrument key", UpstoxApiClient.InvalidInstrumentCode);
            _reads++;
            foreach (string key in keys)
                if (!_prices.ContainsKey(key) || !Still.Contains(key[..3])) _prices[key] = 100m + _reads * 0.05m;
            return Task.FromResult<IReadOnlyDictionary<string, UpstoxQuote>>(keys.ToDictionary(k => k,
                k => new UpstoxQuote(k, _prices[k], k.Contains("INDEX") ? null : 99.5m, 65, k.Contains("INDEX") ? null : 100.5m, 65, 7)));
        }
    }

    private sealed class Sink(Harness desk) : ISparePriceSink
    {
        private readonly List<DateTime> _times = [];
        public List<UpsertLiveTickRequest> Ticks { get; } = [];
        public Exception? Error { get; set; }
        public DateTime LastUtc => _times[^1];
        public DateTime FirstAfter(DateTime utc) => _times.First(t => t > utc);

        public Task PublishAsync(IReadOnlyList<UpsertLiveTickRequest> ticks, DateTime nowUtc, CancellationToken cancellationToken)
        {
            if (Error is not null) throw Error;
            _times.Add(nowUtc);
            Ticks.AddRange(ticks);
            foreach (var tick in ticks) desk.Stored(tick);
            return Task.CompletedTask;
        }
    }

    private sealed class Notifier : ISystemNotifier
    {
        public List<(NotificationSeverity Severity, string Title, string Message)> Sent { get; } = [];
        public TaskCompletionSource? Hold { get; set; }

        public async Task NotifyAsync(NotificationCategory category, NotificationSeverity severity, string title, string message,
            string? underlying = null, string? symbol = null, long? simulationRunId = null, CancellationToken cancellationToken = default)
        {
            if (Hold is not null) await Hold.Task;
            Sent.Add((severity, title, message));
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
    }

    private sealed class Sessions : IMarketSessionService
    {
        /// <summary>"NSE CM": an exchange and a segment that are closed.</summary>
        public HashSet<string> Closed { get; } = [];
        public MarketSessionInfo GetSessionInfo(DateTime utcNow, string exchange, string segment) => throw new NotSupportedException();
        public bool IsMarketOpen(DateTime utcNow, string exchange, string segment) => !Closed.Contains($"{exchange} {segment}");
        public DateTime GetNextMarketOpenUtc(DateTime utcNow, string exchange, string segment) => throw new NotSupportedException();
    }

    private sealed class Options(SparePriceOptions value) : IOptionsMonitor<SparePriceOptions>
    {
        public SparePriceOptions CurrentValue => value;
        public SparePriceOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<SparePriceOptions, string?> listener) => null;
    }

    private sealed class NoCatalog : IProviderCatalog
    {
        public IReadOnlyList<ProviderDescriptor> Descriptors => [];
        public ProviderDescriptor? Find(string providerKey) => null;
    }
}
