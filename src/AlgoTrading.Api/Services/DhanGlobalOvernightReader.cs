using AlgoTrading.Api.Services.AiTrader;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services;

/// <summary>
/// The night's US moves for the morning: the 08:45 morning job's line
/// (<c>GET /api/Dhan/global/overnight</c>) and Ira's 09:10 briefing read the same.
/// </summary>
/// <remarks>
/// <para>
/// Which night: the latest US session that has closed, and only while it is news to
/// NSE, that is, it closed after NSE's last close. So from about 02:30 IST (01:30 in
/// New York's summer) to the next NSE close; a Monday morning reads Friday's US
/// session; after a US holiday there is nothing new, and nothing is said.
/// </para>
/// <para>
/// The NSE side is the counterpart's last session before the US open, from the
/// desk's own minute bars (the live bar store, the candle archive behind it): its
/// last regular-session close and the close before. USD/INR, for an ADR's price in
/// rupees, is the latest daily close of Yahoo's <c>INR=X</c> the global-markets
/// recorder keeps (<c>market_global_daily</c>, "USDINR") on or before the US date.
/// Whatever cannot be read is left out of the line, never guessed.
/// </para>
/// </remarks>
public sealed class DhanGlobalOvernightReader(
    TradingDbContext db,
    ILiveDataService live,
    IMarketSessionService sessions,
    ILogger<DhanGlobalOvernightReader> logger)
{
    /// <summary>The night's view, or null when there is nothing new to say (no recorded session, or none since NSE's last close).</summary>
    public async Task<DhanGlobalOvernightView?> LatestAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var us = LastClosedSession(nowUtc);
        if (us is null || us.CloseUtc <= LastNseCloseUtc(nowUtc)) return null;

        var rows = await db.DhanGlobalSessions.AsNoTracking()
            .Where(s => s.SessionDate == us.Date)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return null;

        var closes = new Dictionary<string, DhanNseClose?>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in rows.Select(r => r.NseSymbol).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            closes[symbol] = await NseCloseAsync(symbol, us.OpenUtc, cancellationToken);

        decimal? usdInr = rows.Any(r => r.Role == DhanGlobalRoles.Adr)
            ? await db.MarketGlobalDaily.AsNoTracking()
                .Where(g => g.Symbol == "USDINR" && g.Date <= us.Date)
                .OrderByDescending(g => g.Date)
                .Select(g => (decimal?)g.Close)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        var moves = rows
            .Select(r => DhanGlobalOvernight.Move(r, r.NseSymbol is { } s ? closes.GetValueOrDefault(s) : null, usdInr))
            .OfType<DhanGlobalMove>()
            .OrderBy(m => m.Ticker, StringComparer.Ordinal)
            .ToList();
        return new DhanGlobalOvernightView(us.Date, us.CloseUtc, moves, DhanGlobalOvernight.Text(us.Date, moves), DhanGlobalOvernight.Brief(moves));
    }

    /// <summary>The latest US session whose close is at or before <paramref name="nowUtc"/>.</summary>
    public static UsEquitySession? LastClosedSession(DateTime nowUtc)
    {
        var session = UsEquityCalendar.LatestOpenedBy(nowUtc);
        if (session is not null && session.CloseUtc > nowUtc)
            session = UsEquityCalendar.LatestOpenedBy(session.OpenUtc.AddTicks(-1));
        return session;
    }

    /// <summary>NSE's last cash close at or before <paramref name="nowUtc"/>, from the exchange calendar; 18 hours back without one.</summary>
    private DateTime LastNseCloseUtc(DateTime nowUtc)
    {
        var day = IstTime.DateOf(nowUtc);
        for (int back = 0; back <= 10; back++)
        {
            var info = sessions.GetSessionInfo(IstTime.MiddayUtc(day.AddDays(-back)), "NSE", "CM");
            if (info.IsTradingDay && info.SessionCloseUtc <= nowUtc) return info.SessionCloseUtc;
        }

        return nowUtc.AddHours(-18);
    }

    /// <summary>The counterpart's last regular-session close before <paramref name="beforeUtc"/>, and the one before it; null without bars.</summary>
    private async Task<DhanNseClose?> NseCloseAsync(string symbol, DateTime beforeUtc, CancellationToken cancellationToken)
    {
        try
        {
            var newestFirst = await live.GetBarsUntilAsync(symbol, "1m", SituationMath.MinutesToRead, beforeUtc, null, cancellationToken);
            var days = SituationMath.Session(newestFirst)
                .GroupBy(b => IstTime.DateOf(b.BarStartUtc))
                .OrderBy(g => g.Key)
                .TakeLast(2)
                .Select(g => (Day: g.Key, Close: g.OrderBy(b => b.BarStartUtc).Last().Close))
                .ToList();
            if (days.Count == 0) return null;
            var last = days[^1];
            return new DhanNseClose(symbol, last.Day, last.Close, days.Count > 1 ? days[0].Close : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The NSE close of {Symbol} could not be read for the US overnight line.", symbol);
            return null;
        }
    }
}
