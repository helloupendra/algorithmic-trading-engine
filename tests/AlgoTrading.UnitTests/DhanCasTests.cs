using AlgoTrading.Api.Services;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The closing-auction recorder's API side: when it starts, what it subscribes,
/// and what it stores.
/// </summary>
/// <remarks>
/// The week of Monday 7 Dec 2026, the auction's first day. Christmas, Friday
/// 25 Dec 2026, stands in for an exchange holiday. Nothing here can show Dhan
/// streaming an auction: none had run when this was written.
/// </remarks>
public class DhanCasTests
{
    private static readonly DateOnly FirstDay = new(2026, 12, 7);
    private static readonly DateOnly Christmas = new(2026, 12, 25);

    private static DateTime Ist(DateOnly day, int h, int mi, int s = 0)
        => new DateTime(day.Year, day.Month, day.Day, h, mi, s, DateTimeKind.Utc).AddMinutes(-330);

    private static DhanCasWindow? Window(DateOnly day, bool tradingDay = true, int closeHour = 15, int closeMinute = 30)
        => DhanCasSchedule.WindowOn(day, tradingDay, Ist(day, closeHour, closeMinute));

    // ---------- the window ----------

    [Fact]
    public void The_window_is_from_two_minutes_before_to_twelve_after_the_cash_close()
    {
        var window = Window(FirstDay)!;
        Assert.Equal(FirstDay, window.Session);
        Assert.Equal(Ist(FirstDay, 15, 28), window.ConnectUtc);
        Assert.Equal(Ist(FirstDay, 15, 42), window.DisconnectUtc);
    }

    [Fact]
    public void A_special_session_moves_the_window_with_its_close()
    {
        var window = Window(FirstDay, closeHour: 19, closeMinute: 15)!;
        Assert.Equal(Ist(FirstDay, 19, 13), window.ConnectUtc);
        Assert.Equal(Ist(FirstDay, 19, 27), window.DisconnectUtc);
    }

    [Fact]
    public void A_holiday_or_a_weekend_has_no_window()
    {
        Assert.Null(Window(Christmas, tradingDay: false));
        Assert.Null(Window(new DateOnly(2026, 12, 12), tradingDay: false));
    }

    [Theory]
    [InlineData(2026, 12, 4)]   // the Friday before: no auction yet
    [InlineData(2026, 12, 1)]
    public void Nothing_is_recorded_before_the_auction_began(int y, int m, int d)
    {
        Assert.Null(Window(new DateOnly(y, m, d)));
        Assert.Equal(FirstDay, EquityMarketHours.ClosingAuctionFrom);
    }

    // ---------- when to start ----------

    private static bool Due(DateTime now, DhanCasDay? day = null) =>
        DhanCasSchedule.Due(now, Window(IstTime.DateOf(now)), day ?? DhanCasDay.None(IstTime.DateOf(now)));

    [Theory]
    [InlineData(15, 27, 59, false)]
    [InlineData(15, 28, 0, true)]
    [InlineData(15, 30, 0, true)]
    [InlineData(15, 38, 59, true)]
    [InlineData(15, 39, 0, false)]   // too late to be worth a socket: at most the random close is left
    [InlineData(15, 45, 0, false)]
    [InlineData(9, 15, 0, false)]
    public void It_starts_inside_the_window_only(int h, int mi, int s, bool due)
    {
        Assert.Equal(due, Due(Ist(FirstDay, h, mi, s)));
    }

    [Fact]
    public void Not_on_a_holiday_even_in_the_window()
    {
        var now = Ist(Christmas, 15, 29);
        Assert.False(DhanCasSchedule.Due(now, Window(Christmas, tradingDay: false), DhanCasDay.None(Christmas)));
    }

    [Fact]
    public void One_process_at_a_time_and_a_pause_between_starts()
    {
        var now = Ist(FirstDay, 15, 30);
        Assert.False(Due(now, new DhanCasDay(FirstDay, 1, now.AddSeconds(-90), Running: true, Stopped: false)));
        Assert.False(Due(now, new DhanCasDay(FirstDay, 1, now.AddSeconds(-10), Running: false, Stopped: false)));
        Assert.True(Due(now, new DhanCasDay(FirstDay, 1, now.AddSeconds(-30), Running: false, Stopped: false)));
    }

    [Fact]
    public void At_most_three_starts_a_day_and_none_after_a_refusal()
    {
        var now = Ist(FirstDay, 15, 31);
        Assert.False(Due(now, new DhanCasDay(FirstDay, DhanCasSchedule.MaxStartsPerDay, now.AddMinutes(-1), false, false)));
        Assert.False(Due(now, new DhanCasDay(FirstDay, 1, now.AddMinutes(-1), Running: false, Stopped: true)));
    }

    [Fact]
    public void Yesterdays_record_does_not_hold_today_back()
    {
        var now = Ist(new DateOnly(2026, 12, 8), 15, 28);
        var yesterday = new DhanCasDay(FirstDay, 3, Ist(FirstDay, 15, 35), false, true);
        Assert.False(DhanCasSchedule.Due(now, Window(new DateOnly(2026, 12, 8)), yesterday));

        var state = new DhanCasState();
        state.Started(FirstDay, Ist(FirstDay, 15, 28));
        state.Ended(FirstDay, Ist(FirstDay, 15, 42), DhanCasExit.Refused, "refused");
        Assert.Equal(DhanCasDay.None(new DateOnly(2026, 12, 8)), state.Today(new DateOnly(2026, 12, 8)));
    }

    [Theory]
    [InlineData(0, DhanCasExit.Recorded, true)]
    [InlineData(3, DhanCasExit.NothingStreamed, true)]
    [InlineData(4, DhanCasExit.Refused, true)]
    [InlineData(1, DhanCasExit.Failed, false)]
    [InlineData(null, DhanCasExit.Failed, false)]
    public void An_exit_code_decides_whether_the_day_may_try_again(int? code, DhanCasExit exit, bool stopped)
    {
        Assert.Equal(exit, DhanCasSchedule.ReadExit(code));

        var state = new DhanCasState();
        state.Started(FirstDay, Ist(FirstDay, 15, 28));
        Assert.True(state.Today(FirstDay).Running);
        state.Ended(FirstDay, Ist(FirstDay, 15, 29), exit, "x");
        Assert.False(state.Today(FirstDay).Running);
        Assert.Equal(stopped, state.Today(FirstDay).Stopped);
        Assert.Equal(1, state.Today(FirstDay).Starts);
    }

    [Fact]
    public void The_command_line_is_the_one_the_python_recorder_reads()
    {
        Assert.Equal(
            ["-m", "market_data.live.dhan_cas", "--session", "2026-12-07", "--until", "2026-12-07T10:12:00Z"],
            DhanCasCommand.Arguments(Window(FirstDay)!));
        Assert.Equal("market_data", ForecastJobRunner.PackageOf(DhanCasCommand.Arguments(Window(FirstDay)!)));
        Assert.Equal("analysis", ForecastJobRunner.PackageOf(["-m", "analysis", "score"]));
        Assert.Throws<ArgumentException>(() => ForecastJobRunner.PackageOf(["script.py"]));
    }

    // ---------- what it subscribes ----------

    private static TradingDbContext Db() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"dhan-cas-{Guid.NewGuid():N}").Options);

    private static void Future(TradingDbContext db, string underlying, DateOnly expiry, string exchange = "NSE") =>
        db.Instruments.Add(new Instrument
        {
            Symbol = $"{exchange}:{underlying}{expiry:yyMMM}FUT".ToUpperInvariant(), Exchange = exchange, InstrumentType = "FUT",
            Underlying = underlying, ExpiryDate = expiry,
        });

    private static void Mapped(TradingDbContext db, string canonical, string vendor) =>
        db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = DhanProvider.Key, CanonicalSymbol = canonical, VendorSymbol = vendor });

    private static DhanCasUniverseBuilder Builder(TradingDbContext db, bool indices = true) =>
        new(db, Options.Create(new DhanSettings { Cas = new DhanCasSettings { SubscribeIndices = indices } }));

    [Fact]
    public async Task The_FnO_stocks_are_subscribed_as_their_cash_instruments_and_the_NSE_indices_last()
    {
        await using var db = Db();
        var expiry = new DateOnly(2026, 12, 29);
        Future(db, "RELIANCE", expiry);
        Future(db, "RELIANCE", expiry.AddMonths(1));
        Future(db, "M&M", expiry);
        Future(db, "NIFTY", expiry);                          // an index: its future is not a stock
        Future(db, "OLDCO", new DateOnly(2026, 11, 24));      // no longer listed
        Future(db, "CRUDEOIL", expiry, exchange: "MCX");      // not NSE
        Mapped(db, "NSE:RELIANCE-EQ", "NSE_EQ:2885:EQUITY");
        Mapped(db, "NSE:M&M-EQ", "NSE_EQ:2031:EQUITY");
        Mapped(db, "NSE:OLDCO-EQ", "NSE_EQ:9999:EQUITY");
        await db.SaveChangesAsync();

        var universe = await Builder(db).BuildAsync(FirstDay);

        Assert.Equal(
            ["NSE:M&M-EQ", "NSE:RELIANCE-EQ", "NSE:NIFTY50-INDEX", "NSE:NIFTYBANK-INDEX", "NSE:FINNIFTY-INDEX", "NSE:MIDCPNIFTY-INDEX", "NSE:NIFTYNXT50-INDEX"],
            universe.Instruments.Select(i => i.Symbol));
        Assert.Equal(new DhanCasInstrument("NSE:RELIANCE-EQ", "NSE_EQ", 2885, "stock"), universe.Instruments[1]);
        Assert.Equal(new DhanCasInstrument("NSE:NIFTY50-INDEX", "IDX_I", 13, "index"), universe.Instruments[2]);
        Assert.Equal((2, 5), (universe.Stocks, universe.Indices));
        Assert.Empty(universe.Warnings);
    }

    [Fact]
    public async Task A_stock_without_a_Dhan_id_is_named_not_guessed()
    {
        await using var db = Db();
        Future(db, "RELIANCE", new DateOnly(2026, 12, 29));
        Future(db, "NEWCO", new DateOnly(2026, 12, 29));
        Mapped(db, "NSE:RELIANCE-EQ", "NSE_EQ:2885:EQUITY");
        await db.SaveChangesAsync();

        var universe = await Builder(db, indices: false).BuildAsync(FirstDay);

        Assert.Equal(["NSE:RELIANCE-EQ"], universe.Instruments.Select(i => i.Symbol));
        Assert.Contains(universe.Warnings, w => w.Contains("NSE:NEWCO-EQ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_empty_instrument_table_says_why_nothing_is_subscribed()
    {
        await using var db = Db();
        var universe = await Builder(db, indices: false).BuildAsync(FirstDay);
        Assert.Empty(universe.Instruments);
        Assert.Contains(universe.Warnings, w => w.Contains("No NSE stock future", StringComparison.Ordinal));
    }

    // ---------- what it stores ----------

    private static readonly byte[] SomeBytes = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();

    private static DhanCasPacketIn Instrument(string raw) => new(
        new DateTime(2026, 12, 7, 10, 1, 2, 500, DateTimeKind.Utc), DhanCasPacketKinds.Instrument, raw,
        Code: 9, Segment: "NSE_EQ", SecurityId: 2885, Symbol: "NSE:RELIANCE-EQ", Iep: 1452.6m, BuyQuantity: 120_000,
        SellQuantity: 95_000, ImbalanceQuantity: -25_000, ReferencePrice: 1449.3m,
        Depth: [[1000m, 900m, 10m, 9m, 1452.5m, 1452.7m]]);

    [Fact]
    public async Task Every_packet_is_stored_as_it_came_with_its_bytes()
    {
        await using var db = Db();
        var store = new DhanCasStore(db);
        var index = new DhanCasPacketIn(new DateTime(2026, 12, 7, 10, 9, 0, DateTimeKind.Utc), DhanCasPacketKinds.Index,
            Convert.ToBase64String(SomeBytes[..33]), Code: 9, Segment: "IDX_I", IndexName: "Nifty 50", IndicativeClose: 24512.35m);

        int stored = await store.StoreAsync(new DhanCasBatch(FirstDay, [Instrument(Convert.ToBase64String(SomeBytes)), index]));

        Assert.Equal(2, stored);
        var rows = await db.DhanCasPackets.AsNoTracking().OrderBy(p => p.ReceivedUtc).ToListAsync();
        var row = rows[0];
        Assert.Equal((FirstDay, "instrument", (short?)9, "NSE_EQ", (long?)2885, "NSE:RELIANCE-EQ"),
            (row.SessionDate, row.Kind, row.ResponseCode, row.ExchangeSegment, row.SecurityId, row.Symbol));
        Assert.Equal((1452.6m, 120_000L, 95_000L, -25_000L, 1449.3m),
            (row.Iep!.Value, row.BuyQuantity!.Value, row.SellQuantity!.Value, row.ImbalanceQuantity!.Value, row.ReferencePrice!.Value));
        Assert.Equal("[[1000,900,10,9,1452.5,1452.7]]", row.DepthJson);
        Assert.Equal(SomeBytes, row.Raw);
        Assert.Equal(DateTimeKind.Utc, row.ReceivedUtc.Kind);
        Assert.Equal(("index", "Nifty 50", 24512.35m), (rows[1].Kind, rows[1].IndexName, rows[1].IndicativeClose!.Value));

        var counts = await store.CountsAsync(FirstDay);
        Assert.Equal(1, counts["instrument"]);
        Assert.Equal(1, counts["index"]);
    }

    [Fact]
    public async Task A_batch_with_one_bad_packet_is_refused_whole()
    {
        await using var db = Db();
        var store = new DhanCasStore(db);
        var good = Instrument(Convert.ToBase64String(SomeBytes));

        await Assert.ThrowsAsync<DhanCasBatchException>(() => store.StoreAsync(new DhanCasBatch(FirstDay, [good, good with { Kind = "quote" }])));
        await Assert.ThrowsAsync<DhanCasBatchException>(() => store.StoreAsync(new DhanCasBatch(FirstDay, [good, good with { Raw = "not base64!" }])));
        await Assert.ThrowsAsync<DhanCasBatchException>(() => store.StoreAsync(new DhanCasBatch(FirstDay, [good with { Raw = string.Empty }])));
        await Assert.ThrowsAsync<DhanCasBatchException>(() => store.StoreAsync(new DhanCasBatch(FirstDay, [good with { Depth = [[1m, 2m]] }])));
        Assert.Equal(0, await db.DhanCasPackets.CountAsync());
    }

    [Fact]
    public void An_unknown_packet_keeps_its_bytes_and_nothing_else()
    {
        var unknown = new DhanCasPacketIn(DateTime.UtcNow, DhanCasPacketKinds.Unknown, Convert.ToBase64String(SomeBytes[..64]), Code: 77);
        var row = Assert.Single(DhanCasStore.ToRows(new DhanCasBatch(FirstDay, [unknown])));
        Assert.Equal(64, row.Raw.Length);
        Assert.Null(row.Iep);
        Assert.Null(row.DepthJson);
    }

    [Fact]
    public void The_outcome_line_names_why_a_day_was_not_recorded()
    {
        Assert.Equal("Dhan sent no auction packet in the whole window. Last line: [dhan-cas] done: 0 instrument packet(s)",
            DhanCasScheduler.Describe(DhanCasExit.NothingStreamed, new ForecastRunResult("exited with code 3", "[dhan-cas] done: 0 instrument packet(s)")));
        Assert.Equal("the recorder exited with code 1.",
            DhanCasScheduler.Describe(DhanCasExit.Failed, new ForecastRunResult("exited with code 1", null)));
    }
}
