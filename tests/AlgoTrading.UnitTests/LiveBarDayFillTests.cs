using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.MarketData;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Domain.Enums;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The morning check of the live bar store: a missing day is filled from the stored
/// candles, or from the history vendors when the store lacks it too.
/// </summary>
/// <remarks>
/// On 2 Dec 2026 the store had no 1 Dec (the desk was down all day) and nothing said so:
/// V2, V2BE and V2OB read 30 Nov as yesterday.
/// </remarks>
public class LiveBarDayFillTests
{
    private const string Nifty = "NSE:NIFTY50-INDEX";
    private static readonly DateOnly Mon30Nov = new(2026, 11, 30);
    private static readonly DateOnly Tue1Dec = new(2026, 12, 1);
    private static readonly DateOnly Wed2Dec = new(2026, 12, 2);

    /// <summary>2 Dec 2026, 08:50 IST: the morning job's time.</summary>
    private static readonly DateTime Morning = Ist(Wed2Dec, 8, 50);

    [Fact]
    public async Task A_missing_yesterday_is_filled_from_the_stored_candles_without_asking_a_broker()
    {
        using var db = NewDb();
        AddCandles(db, Tue1Dec, "fyers");
        var history = new History(db);

        var result = await Fill(db, history).FillAsync(Nifty, day: null, Morning);

        Assert.Equal((LiveBarDayFill.Filled, Tue1Dec, 375, 0, 375, 0, "fyers"),
            (result.State, result.Day, result.Expected, result.Before, result.Added, result.Missing, result.Source));
        Assert.Equal(0, history.Calls);
        var bars = await db.LiveBars.OrderBy(x => x.BarStartUtc).ToListAsync();
        Assert.Equal(375, bars.Count);
        Assert.Equal(Ist(Tue1Dec, 9, 15), bars[0].BarStartUtc);
        Assert.Equal(Ist(Tue1Dec, 15, 29), bars[^1].BarStartUtc);
        Assert.All(bars, b => Assert.Equal(("1m", 0, "fyers"), (b.Resolution, b.TickCount, b.SourceKey)));
    }

    [Fact]
    public async Task A_whole_day_is_left_as_it_is()
    {
        using var db = NewDb();
        AddLiveBars(db, Tue1Dec, from: 0, count: 375);
        AddCandles(db, Tue1Dec, "fyers");

        var result = await Fill(db, new History(db)).FillAsync(Nifty, null, Morning);

        Assert.Equal((LiveBarDayFill.Whole, 375, 0), (result.State, result.Before, result.Added));
        Assert.Equal(375, await db.LiveBars.CountAsync());
    }

    [Fact]
    public async Task A_recorded_bar_is_never_replaced_and_only_the_gap_is_filled()
    {
        using var db = NewDb();
        AddLiveBars(db, Tue1Dec, from: 0, count: 60, close: 1m);
        AddCandles(db, Tue1Dec, "fyers", close: 2m);

        var result = await Fill(db, new History(db)).FillAsync(Nifty, Tue1Dec, Morning);

        Assert.Equal((LiveBarDayFill.Filled, 60, 315), (result.State, result.Before, result.Added));
        var bars = await db.LiveBars.OrderBy(x => x.BarStartUtc).ToListAsync();
        Assert.All(bars.Take(60), b => Assert.Equal((1m, "live"), (b.Close, b.SourceKey)));
        Assert.All(bars.Skip(60), b => Assert.Equal((2m, "fyers"), (b.Close, b.SourceKey)));
    }

    [Fact]
    public async Task When_the_candle_store_lacks_the_day_the_history_vendors_are_asked()
    {
        using var db = NewDb();
        var history = new History(db, request => Candles(request.FromDate, "dhan"));

        var result = await Fill(db, history).FillAsync(Nifty, null, Morning);

        Assert.Equal((LiveBarDayFill.Filled, 375, "dhan"), (result.State, result.Added, result.Source));
        Assert.Equal(1, history.Calls);
        Assert.Equal((Nifty, "1", Tue1Dec, Tue1Dec), (history.Last!.Symbol, history.Last.Resolution, history.Last.FromDate, history.Last.ToDate));
    }

    [Fact]
    public async Task A_vendor_refusal_leaves_the_day_short_and_says_why()
    {
        using var db = NewDb();
        AddCandles(db, Tue1Dec, "fyers", count: 300);
        var history = new History(db, error: new InvalidOperationException("Dhan is not signed in."));

        var result = await Fill(db, history).FillAsync(Nifty, null, Morning);

        Assert.Equal((LiveBarDayFill.Short, 300, 75), (result.State, result.Added, result.Missing));
        Assert.Contains("Dhan is not signed in.", result.Message);
        Assert.Equal(300, await db.LiveBars.CountAsync());
    }

    [Fact]
    public async Task Yesterday_skips_the_weekend_and_a_holiday()
    {
        using var db = NewDb();
        var friday = new DateOnly(2026, 11, 27);

        var result = await Fill(db, new History(db), holidays: friday).FillAsync(Nifty, null, Ist(Mon30Nov, 8, 50), dryRun: true);

        Assert.Equal(new DateOnly(2026, 11, 26), result.Day);
    }

    [Fact]
    public async Task A_holiday_asked_for_by_date_is_closed()
    {
        using var db = NewDb();

        var result = await Fill(db, new History(db), holidays: Tue1Dec).FillAsync(Nifty, Tue1Dec, Morning);

        Assert.Equal((LiveBarDayFill.Closed, 0), (result.State, result.Added));
    }

    [Fact]
    public async Task Today_fills_only_the_minutes_that_ended_more_than_a_minute_ago()
    {
        using var db = NewDb();
        AddCandles(db, Wed2Dec, "dhan");

        var result = await Fill(db, new History(db)).FillAsync(Nifty, Wed2Dec, Ist(Wed2Dec, 10, 40).AddSeconds(30));

        // 09:15 to 10:38: the 10:39 minute ended 30 s ago and is still the live writer's.
        Assert.Equal((LiveBarDayFill.Filled, 84, 84), (result.State, result.Expected, result.Added));
        Assert.Equal(Ist(Wed2Dec, 10, 38), await db.LiveBars.MaxAsync(x => x.BarStartUtc));
    }

    [Fact]
    public async Task A_dry_run_says_what_it_would_add_and_writes_and_asks_nothing()
    {
        using var db = NewDb();
        AddCandles(db, Tue1Dec, "fyers", count: 300);
        var history = new History(db, request => Candles(request.FromDate, "dhan"));

        var result = await Fill(db, history).FillAsync(Nifty, null, Morning, dryRun: true);

        Assert.Equal((LiveBarDayFill.Short, 300, 75), (result.State, result.Added, result.Missing));
        Assert.Contains("would add 300", result.Message);
        Assert.Equal(0, history.Calls);
        Assert.Equal(0, await db.LiveBars.CountAsync());
    }

    private static LiveBarDayFill Fill(TradingDbContext db, IMarketDataService history, params DateOnly[] holidays) =>
        new(db, history, new MarketSessionService(new Calendar(holidays)), NullLogger<LiveBarDayFill>.Instance);

    private static DateTime Ist(DateOnly day, int hour, int minute) =>
        DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(hour, minute)) - IstTime.Offset, DateTimeKind.Utc);

    private static IEnumerable<Candle> Candles(DateOnly day, string source, int count = 375, decimal close = 2m) =>
        Enumerable.Range(0, count).Select(i => new Candle
        {
            Symbol = Nifty,
            Resolution = "1",
            TimeStampUtc = Ist(day, 9, 15).AddMinutes(i),
            Open = close,
            High = close + 1,
            Low = close - 1,
            Close = close,
            Volume = 0,
            SourceKey = source,
        });

    private static void AddCandles(TradingDbContext db, DateOnly day, string source, int count = 375, decimal close = 2m)
    {
        db.Candles.AddRange(Candles(day, source, count, close));
        db.SaveChanges();
    }

    private static void AddLiveBars(TradingDbContext db, DateOnly day, int from, int count, decimal close = 1m)
    {
        db.LiveBars.AddRange(Enumerable.Range(from, count).Select(i => new LiveBar
        {
            Symbol = Nifty,
            Resolution = "1m",
            BarStartUtc = Ist(day, 9, 15).AddMinutes(i),
            Open = close,
            High = close,
            Low = close,
            Close = close,
            TickCount = 60,
            SourceKey = "live",
        }));
        db.SaveChanges();
    }

    private static TradingDbContext NewDb() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"live-bar-fill-{Guid.NewGuid():N}").Options);

    private sealed class History(TradingDbContext db, Func<SyncHistoryRequest, IEnumerable<Candle>>? rows = null, Exception? error = null)
        : IMarketDataService
    {
        public int Calls { get; private set; }
        public SyncHistoryRequest? Last { get; private set; }

        public async Task<IReadOnlyList<CandleResponse>> SyncHistoryAsync(SyncHistoryRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Last = request;
            if (error is not null) throw error;
            db.Candles.AddRange(rows?.Invoke(request) ?? []);
            await db.SaveChangesAsync(cancellationToken);
            return [];
        }

        public Task<IReadOnlyList<CandleResponse>> GetStoredHistoryAsync(GetStoredCandlesRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Calendar(params DateOnly[] holidays) : IMarketCalendar
    {
        public bool IsLoaded => true;

        public MarketHoliday? HolidayOn(string exchange, DateOnly date) =>
            holidays.Contains(date) ? new MarketHoliday { Exchange = exchange, Date = date, Name = "Holiday", Closure = MarketClosure.FullDay } : null;

        public MarketSpecialSession? SpecialSessionOn(string exchange, DateOnly date) => null;

        public bool HasYear(string exchange, int year) => true;

        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
