using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Services.ChainMetrics;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The volume profile page's read over the December 2026 expiry: December
/// expires on Tuesday the 29th, and the two contracts trade some 150 points apart.
/// </summary>
public class VolumeProfileReaderTests
{
    private const string Dec = "NSE:NIFTY26DECFUT", Jan = "NSE:NIFTY27JANFUT";
    private static readonly DateOnly Mon = new(2026, 12, 28), Tue = new(2026, 12, 29), Wed = new(2026, 12, 30);

    private static DateTime At(DateOnly day, int minute) => IstTime.FromIst(day.ToDateTime(new TimeOnly(9, 15))).AddMinutes(minute);

    private static TradingDbContext Desk()
    {
        var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        foreach (var (symbol, expiry) in new[] { (Dec, Tue), (Jan, new DateOnly(2027, 1, 25)), ("NSE:NIFTYNXT5026DECFUT", Tue) })
            db.Instruments.Add(new Instrument { Symbol = symbol, Exchange = "NSE", Segment = "FO", InstrumentType = "FUT", Underlying = "NIFTY", ExpiryDate = expiry });
        // December trades more on Monday, January on Tuesday: the old rule changed contract between them.
        Bar(Mon, Dec, 0, 25416m, 25300m, 900);
        Bar(Mon, Jan, 0, 25542m, 25450m, 800);
        Bar(Tue, Dec, 0, 25440m, 25350m, 700);
        Bar(Tue, Jan, 0, 25590m, 25500m, 900);
        Bar(Tue, Jan, 389, 25430m, 25410m, 50); // 15:44, after December stopped at 15:30
        Bar(Wed, Jan, 0, 25688m, 25460m, 900);
        db.SaveChanges();
        return db;

        void Bar(DateOnly day, string symbol, int minute, decimal high, decimal low, long volume) =>
            db.LiveBars.Add(new LiveBar { Symbol = symbol, Resolution = "1m", BarStartUtc = At(day, minute), Open = low, High = high, Low = low, Close = high, VolumeDelta = volume });
    }

    private static void Packet(TradingDbContext db, DateOnly day, int minute, int pricePaise, bool timed)
    {
        db.DhanTradePackets.Add(new DhanTradePacket
        {
            SecurityId = 1, Symbol = Jan, ExchangeSegment = "NSE_FNO", SessionDate = day, ReceivedUtc = At(day, minute), Seq = minute + 100,
            Kind = DhanTradePacketKinds.Trade, LastPricePaise = pricePaise, Volume = 65, VolumeDelta = 65, TradeTimeUtc = timed ? At(day, minute) : null,
        });
        db.SaveChanges();
    }

    private static VolumeProfileReader Reader(TradingDbContext db, DateTime now) =>
        new(db, new MarketSessionService(new AiAgentsTests.WeekendsOnly()), new DhanTradesStore(db), time: new AiAgentsTests.FixedTime(now));

    [Fact]
    public async Task Every_session_shown_is_of_one_contract_the_nearest_on_the_last_day()
    {
        using var db = Desk();
        var today = await Reader(db, At(Wed, 200)).GetAsync("NIFTY", null, null);
        Assert.Equal([Jan, Jan, Jan], today.Sessions.Select(s => s.FutureSymbol));
        Assert.Equal([Dec, Dec, Jan], today.Sessions.Select(s => s.NearestSymbol));
        Assert.True(today.Live);

        var expiry = await Reader(db, At(Wed, 200)).GetAsync("NIFTY", Tue, null);
        Assert.Equal([Dec, Dec], expiry.Sessions.Select(s => s.FutureSymbol));
        Assert.Equal((25440m, 25350m), (expiry.Sessions[^1].DayHigh, expiry.Sessions[^1].DayLow));
    }

    [Fact]
    public async Task A_day_runs_to_the_derivatives_close_and_an_expiry_day_to_the_cash_close()
    {
        using var db = Desk();
        var jan = await Reader(db, At(Wed, 200)).GetAsync("NIFTY", null, null);
        Assert.Equal([0, 389], jan.Sessions[1].Minutes);
        Assert.Equal(390, jan.Sessions[1].SessionMinutes);

        var dec = await Reader(db, At(Wed, 200)).GetAsync("NIFTY", Tue, null);
        Assert.Equal([390, 375], dec.Sessions.Select(s => s.SessionMinutes));
    }

    [Fact]
    public async Task The_days_high_and_low_are_the_footprints_and_yesterdays_repeated_price_is_not_among_them()
    {
        using var db = Desk();
        Packet(db, Wed, -15, 2_580_000, timed: false); // 09:00: the day before's price, nothing traded
        Packet(db, Wed, -6, 2_546_000, timed: true);   // 09:09: the auction
        Packet(db, Wed, 30, 2_569_000, timed: true);   // a trade the bars missed
        var s = (await Reader(db, At(Wed, 200)).GetAsync("NIFTY", null, null)).Sessions[^1];
        Assert.Equal((25690m, 25460m), (s.DayHigh, s.DayLow));
        Assert.Equal(25688m, s.High.Max());
    }

    [Fact]
    public async Task With_no_future_listed_or_no_bars_it_says_so()
    {
        using var db = Desk();
        var none = await Reader(db, At(Wed, 200)).GetAsync("SENSEX", null, null);
        Assert.Contains("No NSE future of SENSEX", none.Reason);
        var early = await Reader(db, At(Wed, 200)).GetAsync("NIFTY", new DateOnly(2026, 11, 2), null);
        Assert.Contains("NIFTY26DECFUT", early.Reason);
    }

    [Fact]
    public async Task Zones_are_read_for_a_moment_from_the_contract_asked_and_nothing_after_it()
    {
        using var db = Desk();
        VolumeProfileReader.ZonesQuery Ask(DateOnly? day = null, string? symbol = null, TimeOnly? at = null, string mode = VolumeZones.Fixed) =>
            new("nifty", day, symbol, at, mode, 5, 360);

        var now = await Reader(db, At(Wed, 200)).GetZonesAsync(Ask());
        Assert.Equal((Jan, 25688m, 4), (now.FutureSymbol, now.Price, now.Candles));
        Assert.Equal(At(Wed, 1), now.AsOfUtc);

        // Tuesday at 09:16 knows Monday and Tuesday's first minute, in the contract the page shows.
        var then = await Reader(db, At(Wed, 200)).GetZonesAsync(Ask(Tue, Jan, new TimeOnly(9, 16)));
        Assert.Equal((Jan, 25590m, 2, 25590m), (then.FutureSymbol, then.Price, then.Candles, then.High));
        Assert.Equal(Dec, (await Reader(db, At(Wed, 200)).GetZonesAsync(Ask(Tue))).FutureSymbol);

        var session = await Reader(db, At(Wed, 200)).GetZonesAsync(Ask(Wed, mode: VolumeZones.Session, at: new TimeOnly(9, 15)));
        Assert.Empty(session.Zones);
        Assert.Contains("Nothing of 30 Dec had traded", session.Reason);
        Assert.Contains("is not a future of NIFTY", (await Reader(db, At(Wed, 200)).GetZonesAsync(Ask(symbol: "NSE:RELIANCE26DECFUT"))).Reason);
    }
}
