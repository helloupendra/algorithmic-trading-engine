using System.Text.Json;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Services;
using AlgoTrading.Application.UseCases.MarketData;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The stored-history inventory (GET api/MarketData/coverage) reads candle_coverage, which
/// <see cref="CandleCoverageService"/> keeps: new candles found by Id and their pairs recounted
/// every minute, every pair recounted each night at quiet hours. Until 12 Dec 2026 the endpoint
/// grouped every candle per request and timed out at about 95 million rows (incident #623).
/// The SQL itself is checked on PostgreSQL in CandleCoverageStoreTests.
/// </summary>
public class CandleCoverageTests
{
    // Monday 14 Dec 2026, a weekday; Saturday 12 Dec 2026, the weekend.
    private static readonly DateOnly Mon14Dec = new(2026, 12, 14);
    private static readonly DateOnly Tue15Dec = new(2026, 12, 15);
    private static readonly DateOnly Sat12Dec = new(2026, 12, 12);

    private const string Nifty = "NSE:NIFTY50-INDEX";
    private const string Tcs = "NSE:TCS-EQ";
    private const string Vix = "NSE:INDIAVIX-INDEX";

    private static DateTime Ist(DateOnly day, int hour, int minute) => IstTime.FromIst(day.ToDateTime(new TimeOnly(hour, minute)));

    // ---------- which Ids a look reads ----------

    [Fact]
    public void No_look_is_made_before_the_first_full_count_sets_where_to_start()
    {
        Assert.Null(CandleCoveragePlan.NextRange(new CandleCoverageState(), maxId: 500));
    }

    [Fact]
    public void Every_new_id_is_read_by_two_looks_in_a_row_then_the_looks_go_quiet()
    {
        var state = new CandleCoverageState { ScannedThroughId = 100, RescanFromId = 100 };

        Assert.Equal((100L, 150L), Look(state, maxId: 150));
        // A writer that took Ids 101-150 before the first look and committed after it is seen here.
        Assert.Equal((100L, 160L), Look(state, maxId: 160));
        Assert.Equal((150L, 160L), Look(state, maxId: 160));
        var idle = CandleCoveragePlan.NextRange(state, 160)!.Value;
        Assert.True(idle.IsEmpty);
        Assert.Equal((160L, 160L), (idle.NextRescanFromId, idle.NextScannedThroughId));
    }

    [Fact]
    public void A_big_import_is_read_a_slice_a_look_and_only_its_newest_slice_twice()
    {
        var state = new CandleCoverageState { ScannedThroughId = 0, RescanFromId = 0 };

        Assert.Equal((0L, 1_000L), Look(state, maxId: 2_500, idsPerLook: 1_000));
        Assert.Equal((1_000L, 2_000L), Look(state, maxId: 2_500, idsPerLook: 1_000));
        Assert.Equal((2_000L, 2_500L), Look(state, maxId: 2_500, idsPerLook: 1_000));
        Assert.Equal((2_000L, 2_500L), Look(state, maxId: 2_500, idsPerLook: 1_000));
        Assert.True(CandleCoveragePlan.NextRange(state, 2_500, 1_000)!.Value.IsEmpty);
    }

    [Fact]
    public void When_the_newest_candles_are_deleted_the_next_ones_are_still_seen()
    {
        var state = new CandleCoverageState { ScannedThroughId = 500, RescanFromId = 500 };

        Assert.True(CandleCoveragePlan.NextRange(state, 300)!.Value.IsEmpty);
        Assert.Equal((300L, 300L), Look(state, maxId: 300));
        Assert.Equal((300L, 310L), Look(state, maxId: 310));
    }

    private static (long After, long Through) Look(CandleCoverageState state, long maxId, long idsPerLook = CandleCoveragePlan.IdsPerLook)
    {
        var range = CandleCoveragePlan.NextRange(state, maxId, idsPerLook)!.Value;
        state.RescanFromId = range.NextRescanFromId;
        state.ScannedThroughId = range.NextScannedThroughId;
        return (range.AfterId, range.ThroughId);
    }

    // ---------- when the full count runs ----------

    [Theory]
    [InlineData(0, 59, false)]   // the archive and its checks may still be running
    [InlineData(1, 0, true)]
    [InlineData(8, 29, true)]
    [InlineData(8, 30, false)]   // half an hour before MCX opens
    [InlineData(12, 0, false)]
    [InlineData(23, 59, false)]
    public void On_a_weekday_the_whole_table_is_read_only_from_01_00_to_08_30_IST(int hour, int minute, bool quiet)
    {
        Assert.Equal(quiet, CandleCoveragePlan.Quiet(Ist(Mon14Dec, hour, minute)));
        Assert.Equal(quiet, CandleCoveragePlan.MayCountAll(Ist(Mon14Dec, hour, minute), smallTable: false));
        // A new install's table is small enough to count at any hour.
        Assert.True(CandleCoveragePlan.MayCountAll(Ist(Mon14Dec, hour, minute), smallTable: true));
    }

    [Fact]
    public void At_the_weekend_it_may_be_read_at_any_hour()
    {
        Assert.True(CandleCoveragePlan.Quiet(Ist(Sat12Dec, 14, 0)));
        Assert.True(CandleCoveragePlan.Quiet(Ist(Sat12Dec.AddDays(1), 23, 0)));
    }

    [Fact]
    public void A_full_count_is_due_the_first_time_and_then_once_a_night_from_02_30_IST()
    {
        Assert.True(CandleCoveragePlan.PassDue(new CandleCoverageState(), Ist(Mon14Dec, 14, 0)));

        var counted = new CandleCoverageState { LastPassStartedUtc = Ist(Mon14Dec, 2, 30), LastPassCompletedUtc = Ist(Mon14Dec, 2, 33) };
        Assert.False(CandleCoveragePlan.PassDue(counted, Ist(Mon14Dec, 23, 0)));
        Assert.False(CandleCoveragePlan.PassDue(counted, Ist(Tue15Dec, 2, 29)));
        Assert.True(CandleCoveragePlan.PassDue(counted, Ist(Tue15Dec, 2, 30)));

        // A count begun at the weekend's deploy, in the afternoon, is followed by the night's.
        var first = new CandleCoverageState { LastPassStartedUtc = Ist(Sat12Dec, 15, 0), LastPassCompletedUtc = Ist(Sat12Dec, 15, 4) };
        Assert.False(CandleCoveragePlan.PassDue(first, Ist(Sat12Dec.AddDays(1), 2, 29)));
        Assert.True(CandleCoveragePlan.PassDue(first, Ist(Sat12Dec.AddDays(1), 2, 30)));

        // One in progress goes on whenever it may.
        Assert.True(CandleCoveragePlan.PassDue(new CandleCoverageState { PassStartedUtc = Ist(Mon14Dec, 2, 30), LastPassStartedUtc = Ist(Mon14Dec, 2, 30), LastPassCompletedUtc = Ist(Mon14Dec, 2, 33) }, Ist(Mon14Dec, 3, 0)));
    }

    [Fact]
    public void The_counters_place_survives_a_restart_and_a_damaged_value_starts_again()
    {
        var state = new CandleCoverageState
        {
            ScannedThroughId = 143_557_005,
            RescanFromId = 143_556_000,
            PassStartedUtc = Ist(Mon14Dec, 2, 30),
            PassAfterSymbol = Nifty,
            PassAfterResolution = "5",
            PassPairs = 12,
            PassCandles = 1_234_567,
        };

        var read = CandleCoverageState.Read(state.Write());
        Assert.Equal(
            (state.ScannedThroughId, state.RescanFromId, state.PassStartedUtc, state.PassAfterSymbol, state.PassAfterResolution, state.PassPairs, state.PassCandles, false),
            (read.ScannedThroughId, read.RescanFromId, read.PassStartedUtc, read.PassAfterSymbol, read.PassAfterResolution, read.PassPairs, read.PassCandles, read.Ready));
        Assert.True(state.Write().Length < 2_000, "system_settings holds 2,000 characters");

        Assert.Null(CandleCoverageState.Read("{not json").ScannedThroughId);
        Assert.False(CandleCoverageState.Read(null).Ready);
    }

    // ---------- the counter ----------

    [Fact]
    public async Task The_first_count_reports_what_the_old_group_by_did()
    {
        var (service, db) = Counter();
        AddCandles(db, Nifty, "1", Ist(Mon14Dec, 9, 15), 375);
        AddCandles(db, Nifty, "5", Ist(Mon14Dec, 9, 15), 75, step: 5);
        AddCandles(db, Tcs, "1", Ist(Mon14Dec, 9, 15), 10);

        await service.TickAsync(Ist(Mon14Dec, 14, 0), CancellationToken.None);

        Assert.Equal(OldGroupBy(db), CountedRows(db));
        var state = State(db);
        Assert.True(state.Ready);
        Assert.Null(state.PassStartedUtc);
        Assert.Equal((3L, 460L), (state.LastPassPairs, state.LastPassCandles));
        Assert.Equal(MaxId(db), state.ScannedThroughId);
    }

    [Fact]
    public async Task New_candles_of_a_pair_and_a_new_pair_are_counted_at_the_next_look()
    {
        var (service, db) = Counter();
        AddCandles(db, Nifty, "1", Ist(Mon14Dec, 9, 15), 375);
        await service.TickAsync(Ist(Mon14Dec, 14, 0), CancellationToken.None);

        // A backfill of the morning before, and a symbol stored for the first time.
        AddCandles(db, Nifty, "1", Ist(Mon14Dec.AddDays(-3), 9, 15), 375);
        AddCandles(db, Vix, "1", Ist(Mon14Dec, 9, 15), 5);
        await service.TickAsync(Ist(Mon14Dec, 14, 1), CancellationToken.None);

        Assert.Equal(OldGroupBy(db), CountedRows(db));
        Assert.Equal(Ist(Mon14Dec.AddDays(-3), 9, 15), Counted(db).Single(c => c.Symbol == Nifty).FirstUtc);
    }

    [Fact]
    public async Task Deleted_candles_are_corrected_by_the_night_s_full_count()
    {
        var (service, db) = Counter();
        AddCandles(db, Nifty, "1", Ist(Mon14Dec, 9, 15), 375);
        AddCandles(db, Tcs, "1", Ist(Mon14Dec, 9, 15), 10);
        await service.TickAsync(Ist(Mon14Dec, 14, 0), CancellationToken.None);

        // A delete leaves no new Id behind, so the minute's looks cannot see it ...
        db.Candles.RemoveRange(db.Candles.Where(c => c.Symbol == Tcs));
        db.Candles.RemoveRange(db.Candles.Where(c => c.Symbol == Nifty && c.TimeStampUtc >= Ist(Mon14Dec, 15, 0)));
        await db.SaveChangesAsync();
        await service.TickAsync(Ist(Mon14Dec, 14, 1), CancellationToken.None);
        await service.TickAsync(Ist(Tue15Dec, 2, 29), CancellationToken.None);
        Assert.Contains(Counted(db), c => c.Symbol == Tcs);

        // ... and the night's count, due from 02:30, can.
        await service.TickAsync(Ist(Tue15Dec, 2, 30), CancellationToken.None);
        Assert.Equal(OldGroupBy(db), CountedRows(db));
        Assert.Equal(Ist(Tue15Dec, 2, 30), State(db).LastPassStartedUtc);
    }

    [Fact]
    public async Task A_full_count_cut_short_goes_on_from_where_it_stopped()
    {
        var (service, db) = Counter();
        AddCandles(db, Nifty, "1", Ist(Mon14Dec, 9, 15), 3);
        AddCandles(db, Tcs, "1", Ist(Mon14Dec, 9, 15), 4);
        AddCandles(db, Vix, "1", Ist(Mon14Dec, 9, 15), 5);

        // A count that reached NIFTY (ordinal order: INDIAVIX, NIFTY50, TCS) before the API restarted.
        var started = Ist(Tue15Dec, 2, 30);
        db.CandleCoverage.Add(new CandleCoverage { Symbol = Vix, Resolution = "1", FirstUtc = started, LastUtc = started, BarCount = 999, CountedUtc = started.AddMinutes(1) });
        db.CandleCoverage.Add(new CandleCoverage { Symbol = Nifty, Resolution = "1", FirstUtc = started, LastUtc = started, BarCount = 998, CountedUtc = started.AddMinutes(1) });
        db.CandleCoverage.Add(new CandleCoverage { Symbol = "NSE:GONE-EQ", Resolution = "1", FirstUtc = started, LastUtc = started, BarCount = 7, CountedUtc = started.AddDays(-1) });
        await new CandleCoverageStore(db).SaveStateAsync(new CandleCoverageState
        {
            ScannedThroughId = MaxId(db),
            RescanFromId = MaxId(db),
            LastPassStartedUtc = started.AddDays(-1),
            LastPassCompletedUtc = started.AddDays(-1).AddMinutes(3),
            PassStartedUtc = started,
            PassAfterSymbol = Nifty,
            PassAfterResolution = "1",
            PassPairs = 2,
            PassCandles = 8,
        }, CancellationToken.None);

        await service.TickAsync(Ist(Tue15Dec, 2, 40), CancellationToken.None);

        var counted = Counted(db);
        Assert.Equal(999, counted.Single(c => c.Symbol == Vix).BarCount);      // not counted again
        Assert.Equal(4, counted.Single(c => c.Symbol == Tcs).BarCount);        // counted now
        Assert.DoesNotContain(counted, c => c.Symbol == "NSE:GONE-EQ");        // not stored any more
        var state = State(db);
        Assert.Equal((started, 3L, 12L), (state.LastPassStartedUtc!.Value, state.LastPassPairs, state.LastPassCandles));
        Assert.Null(state.PassAfterSymbol);
    }

    // ---------- the endpoint ----------

    [Fact]
    public async Task The_endpoint_serves_the_counted_pairs_beside_the_live_bars_in_the_old_shape()
    {
        var db = Db();
        db.CandleCoverage.Add(new CandleCoverage { Symbol = Nifty, Resolution = "5", FirstUtc = Ist(Mon14Dec.AddDays(-2000), 9, 15), LastUtc = Ist(Mon14Dec, 15, 25), BarCount = 123_456, CountedUtc = Ist(Mon14Dec, 23, 0) });
        db.CandleCoverage.Add(new CandleCoverage { Symbol = Nifty, Resolution = "1", FirstUtc = Ist(Mon14Dec.AddDays(-2000), 9, 15), LastUtc = Ist(Mon14Dec, 15, 29), BarCount = 617_283, CountedUtc = Ist(Mon14Dec, 23, 0) });
        db.LiveBars.Add(new LiveBar { Symbol = Nifty, Resolution = "1", BarStartUtc = Ist(Tue15Dec, 9, 15), UpdatedUtc = Ist(Tue15Dec, 9, 16) });
        db.LiveBars.Add(new LiveBar { Symbol = Nifty, Resolution = "1", BarStartUtc = Ist(Tue15Dec, 9, 16), UpdatedUtc = Ist(Tue15Dec, 9, 17) });
        await db.SaveChangesAsync();
        await new CandleCoverageStore(db).SaveStateAsync(new CandleCoverageState { LastPassStartedUtc = Ist(Mon14Dec, 2, 30), LastPassCompletedUtc = Ist(Mon14Dec, 2, 33) }, CancellationToken.None);

        var result = Assert.IsType<OkObjectResult>(await Controller(db).GetCoverage(CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var rows = json.RootElement.EnumerateArray().ToList();

        Assert.Equal(["backfill 1", "backfill 5", "live 1"], rows.Select(r => $"{r.GetProperty("source").GetString()} {r.GetProperty("resolution").GetString()}"));
        Assert.Equal(["symbol", "resolution", "fromUtc", "toUtc", "barCount", "source"], rows[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(617_283, rows[0].GetProperty("barCount").GetInt64());
        Assert.Equal(Ist(Mon14Dec, 15, 29), rows[0].GetProperty("toUtc").GetDateTime());
        Assert.Equal(2, rows[2].GetProperty("barCount").GetInt64());
        Assert.Equal(Ist(Tue15Dec, 9, 16), rows[2].GetProperty("toUtc").GetDateTime());
    }

    [Fact]
    public async Task Before_the_first_count_has_finished_the_endpoint_says_so_rather_than_list_part_of_it()
    {
        var db = Db();
        db.CandleCoverage.Add(new CandleCoverage { Symbol = Nifty, Resolution = "1", FirstUtc = Ist(Mon14Dec, 9, 15), LastUtc = Ist(Mon14Dec, 15, 29), BarCount = 375, CountedUtc = Ist(Mon14Dec, 23, 0) });
        await db.SaveChangesAsync();
        await new CandleCoverageStore(db).SaveStateAsync(new CandleCoverageState { PassStartedUtc = Ist(Mon14Dec, 23, 0), ScannedThroughId = 1 }, CancellationToken.None);

        var result = Assert.IsType<ObjectResult>(await Controller(db).GetCoverage(CancellationToken.None));
        Assert.Equal(503, result.StatusCode);
        Assert.Contains("counted for the first time", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task Backtest_option_coverage_reads_the_counted_inventory_not_the_candles()
    {
        var db = Db();
        AddOptionInstruments(db);
        db.CandleCoverage.Add(new CandleCoverage { Symbol = "NSE:NIFTY26DEC26000CE", Resolution = "1", FirstUtc = Ist(Mon14Dec, 9, 15), LastUtc = Ist(Tue15Dec, 15, 29), BarCount = 750, CountedUtc = Ist(Tue15Dec, 23, 0) });
        db.CandleCoverage.Add(new CandleCoverage { Symbol = "NSE:NIFTY26DEC26000CE", Resolution = "5", FirstUtc = Ist(Mon14Dec.AddDays(-3), 9, 15), LastUtc = Ist(Tue15Dec, 15, 25), BarCount = 300, CountedUtc = Ist(Tue15Dec, 23, 0) });
        db.CandleCoverage.Add(new CandleCoverage { Symbol = "NSE:NIFTY27JAN26000PE", Resolution = "1", FirstUtc = Ist(Mon14Dec, 10, 0), LastUtc = Ist(Tue15Dec, 15, 29), BarCount = 700, CountedUtc = Ist(Tue15Dec, 23, 0) });
        db.CandleCoverage.Add(new CandleCoverage { Symbol = "NSE:BANKNIFTY26DEC55000CE", Resolution = "1", FirstUtc = Ist(Mon14Dec.AddDays(-30), 9, 15), LastUtc = Ist(Tue15Dec.AddDays(1), 15, 29), BarCount = 9, CountedUtc = Ist(Tue15Dec, 23, 0) });
        db.CandleCoverage.Add(new CandleCoverage { Symbol = "NSE:NIFTY26DECFUT", Resolution = "1", FirstUtc = Ist(Mon14Dec.AddDays(-30), 9, 15), LastUtc = Ist(Tue15Dec.AddDays(1), 15, 29), BarCount = 9, CountedUtc = Ist(Tue15Dec, 23, 0) });
        await db.SaveChangesAsync();
        await new CandleCoverageStore(db).SaveStateAsync(new CandleCoverageState { LastPassStartedUtc = Ist(Tue15Dec, 2, 30), LastPassCompletedUtc = Ist(Tue15Dec, 2, 33) }, CancellationToken.None);

        var coverage = await BacktestDataService.ReadOptionCoverageAsync(db, "NIFTY", CancellationToken.None);

        Assert.Equal(2, coverage.Symbols);
        Assert.Equal(Ist(Mon14Dec.AddDays(-3), 9, 15), coverage.FirstUtc);
        Assert.Equal(Ist(Tue15Dec, 15, 29), coverage.LastUtc);
        Assert.Equal(["2026-12-29", "2027-01-26"], coverage.Expiries);
    }

    [Fact]
    public async Task Backtest_option_coverage_reads_the_candles_until_the_first_full_count()
    {
        var db = Db();
        AddOptionInstruments(db);
        AddCandles(db, "NSE:NIFTY26DEC26000CE", "1", Ist(Mon14Dec, 9, 15), 3);
        // A pair the unfinished first count has reached: not the whole inventory yet.
        db.CandleCoverage.Add(new CandleCoverage { Symbol = "NSE:NIFTY27JAN26000PE", Resolution = "1", FirstUtc = Ist(Mon14Dec, 10, 0), LastUtc = Ist(Tue15Dec, 15, 29), BarCount = 700, CountedUtc = Ist(Tue15Dec, 23, 0) });
        await db.SaveChangesAsync();
        await new CandleCoverageStore(db).SaveStateAsync(new CandleCoverageState { PassStartedUtc = Ist(Tue15Dec, 2, 30), ScannedThroughId = 1 }, CancellationToken.None);

        var coverage = await BacktestDataService.ReadOptionCoverageAsync(db, "NIFTY", CancellationToken.None);

        Assert.Equal(1, coverage.Symbols);
        Assert.Equal(Ist(Mon14Dec, 9, 15), coverage.FirstUtc);
        Assert.Equal(Ist(Mon14Dec, 9, 17), coverage.LastUtc);
        Assert.Equal(["2026-12-29"], coverage.Expiries);
    }

    private static void AddOptionInstruments(TradingDbContext db)
    {
        db.Instruments.Add(new Instrument { Symbol = "NSE:NIFTY26DEC26000CE", Exchange = "NSE", InstrumentType = "OPTIDX", Underlying = "NIFTY", OptionType = "CE", ExpiryDate = new DateOnly(2026, 12, 29) });
        db.Instruments.Add(new Instrument { Symbol = "NSE:NIFTY27JAN26000PE", Exchange = "NSE", InstrumentType = "OPTIDX", Underlying = "NIFTY", OptionType = "PE", ExpiryDate = new DateOnly(2027, 1, 26) });
        db.Instruments.Add(new Instrument { Symbol = "NSE:BANKNIFTY26DEC55000CE", Exchange = "NSE", InstrumentType = "OPTIDX", Underlying = "BANKNIFTY", OptionType = "CE", ExpiryDate = new DateOnly(2026, 12, 29) });
        db.Instruments.Add(new Instrument { Symbol = "NSE:NIFTY26DECFUT", Exchange = "NSE", InstrumentType = "FUTIDX", Underlying = "NIFTY", ExpiryDate = new DateOnly(2026, 12, 29) });
        db.SaveChanges();
    }

    // ------------------------------------------------------------------

    private static TradingDbContext Db() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"coverage-{Guid.NewGuid():N}").Options);

    private static (CandleCoverageService Service, TradingDbContext Db) Counter()
    {
        string name = $"coverage-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<TradingDbContext>(o => o.UseInMemoryDatabase(name));
        var provider = services.BuildServiceProvider();
        var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(name).Options);
        return (new CandleCoverageService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<CandleCoverageService>.Instance), db);
    }

    private static MarketDataController Controller(TradingDbContext db) =>
        new(new SyncHistoryUseCase(null!), new GetStoredCandlesUseCase(null!), db, new MemoryCache(new MemoryCacheOptions()));

    private static void AddCandles(TradingDbContext db, string symbol, string resolution, DateTime fromUtc, int count, int step = 1)
    {
        for (int i = 0; i < count; i++)
        {
            db.Candles.Add(new Candle
            {
                Symbol = symbol,
                Resolution = resolution,
                TimeStampUtc = fromUtc.AddMinutes(i * step),
                Open = 100, High = 101, Low = 99, Close = 100.5m,
                SourceKey = "test",
            });
        }

        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    /// <summary>What GET api/MarketData/coverage computed per request until 12 Dec 2026.</summary>
    private static List<(string, string, DateTime, DateTime, long)> OldGroupBy(TradingDbContext db) =>
        db.Candles.AsNoTracking()
            .GroupBy(c => new { c.Symbol, c.Resolution })
            .Select(g => new { g.Key.Symbol, g.Key.Resolution, From = g.Min(x => x.TimeStampUtc), To = g.Max(x => x.TimeStampUtc), Count = g.LongCount() })
            .AsEnumerable()
            .Select(g => (g.Symbol, g.Resolution, g.From, g.To, g.Count))
            .OrderBy(g => g.Symbol, StringComparer.Ordinal).ThenBy(g => g.Resolution, StringComparer.Ordinal)
            .ToList();

    private static List<CandleCoverage> Counted(TradingDbContext db)
    {
        db.ChangeTracker.Clear();
        return db.CandleCoverage.AsNoTracking().AsEnumerable()
            .OrderBy(c => c.Symbol, StringComparer.Ordinal).ThenBy(c => c.Resolution, StringComparer.Ordinal)
            .ToList();
    }

    private static List<(string, string, DateTime, DateTime, long)> CountedRows(TradingDbContext db) =>
        Counted(db).Select(c => (c.Symbol, c.Resolution, c.FirstUtc, c.LastUtc, c.BarCount)).ToList();

    private static CandleCoverageState State(TradingDbContext db) =>
        CandleCoverageState.Read(db.SystemSettings.AsNoTracking().Single(s => s.Key == CandleCoverageState.SettingKey).Value);

    private static long MaxId(TradingDbContext db) => db.Candles.AsNoTracking().Max(c => c.Id);
}
