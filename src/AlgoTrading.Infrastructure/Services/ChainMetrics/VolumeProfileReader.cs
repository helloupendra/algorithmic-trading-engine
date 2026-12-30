using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.OptionChain;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// Reads the volume profile page's sessions: the near future's one-minute bars
/// and the index's closes over the last few sessions, handed to
/// <see cref="VolumeProfileMath.Sessions"/>.
/// </summary>
/// <remarks>Read-only. Kept 15 seconds while the last session is today, two hours once it is past.</remarks>
public sealed class VolumeProfileReader
{
    private static readonly TimeSpan TodayFor = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PastFor = TimeSpan.FromHours(2);

    private readonly TradingDbContext _db;
    private readonly IMarketSessionService _sessions;
    private readonly DhanTradesStore _trades;
    private readonly IMemoryCache? _cache;
    private readonly TimeProvider _time;

    public VolumeProfileReader(TradingDbContext db, IMarketSessionService sessions, DhanTradesStore trades, IMemoryCache? cache = null, TimeProvider? time = null)
    {
        _db = db;
        _sessions = sessions;
        _trades = trades;
        _cache = cache;
        _time = time ?? TimeProvider.System;
    }

    public async Task<VolumeProfileResponse> GetAsync(string underlying, DateOnly? day, int? sessions, CancellationToken cancellationToken = default)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();
        var now = _time.GetUtcNow().UtcDateTime;
        var today = IstTime.DateOf(now);
        var through = day ?? today;
        int count = Math.Clamp(sessions ?? VolumeProfileMath.DefaultSessions, 1, VolumeProfileMath.MaxSessions);

        string cacheKey = $"volume-profile:{key}:{through:yyyy-MM-dd}:{count}";
        if (_cache is not null && _cache.TryGetValue(cacheKey, out VolumeProfileResponse? cached) && cached is not null)
            return cached;

        var response = await ReadAsync(key, through, count, today, now, cancellationToken);
        _cache?.Set(cacheKey, response, through >= today ? TodayFor : PastFor);
        return response;
    }

    private async Task<VolumeProfileResponse> ReadAsync(string key, DateOnly through, int count, DateOnly today, DateTime now, CancellationToken cancellationToken)
    {
        // Enough calendar days for the sessions asked, past weekends and holidays.
        var from = through.AddDays(-(count * 2 + 6));
        var response = new VolumeProfileResponse { Underlying = key, ThroughDate = through, ServerUtc = now };

        var listed = await _db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && i.InstrumentType == "FUT" && i.Underlying == key && i.ExpiryDate != null && i.ExpiryDate >= from)
            .Select(i => new VolumeProfileMath.Contract(i.Symbol, i.ExpiryDate!.Value))
            .ToListAsync(cancellationToken);
        if (VolumeProfileMath.ContractOn(listed, key, through) is not { } contract)
        {
            response.Reason = $"No NSE future of {key} is listed for {through:dd MMM yyyy}, so there is no volume to profile.";
            return response;
        }

        // An index future trades to the derivatives' close, and on its expiry day only to the cash close.
        int MinutesOn(DateOnly d)
        {
            var info = _sessions.GetSessionInfo(IstTime.MiddayUtc(d), "NSE", d == contract.Expiry ? "CM" : "FO");
            int minutes = (int)(info.SessionCloseUtc - info.SessionOpenUtc).TotalMinutes;
            return info.IsTradingDay && minutes > 0 ? minutes : VolumeProfileMath.CashMinutes;
        }

        var start = IstTime.FromIst(from.ToDateTime(new TimeOnly(9, 15)));
        var end = IstTime.FromIst(through.ToDateTime(new TimeOnly(9, 15))).AddMinutes(MinutesOn(through));
        response.Live = through == today && now >= IstTime.FromIst(today.ToDateTime(new TimeOnly(9, 15))) && now < end;

        var futures = await _db.LiveBars.AsNoTracking()
            .Where(b => b.Symbol == contract.Symbol && b.Resolution == "1m" && b.BarStartUtc >= start && b.BarStartUtc < end)
            .Select(b => new VolumeProfileMath.FutureRow(b.Symbol, b.BarStartUtc, b.Open, b.High, b.Low, b.Close, b.VolumeDelta))
            .ToListAsync(cancellationToken);

        string indexSymbol = UnderlyingCatalog.SpotSymbolFor(key);
        var index = string.IsNullOrEmpty(indexSymbol)
            ? []
            : await _db.LiveBars.AsNoTracking()
                .Where(b => b.Symbol == indexSymbol && b.Resolution == "1m" && b.BarStartUtc >= start && b.BarStartUtc < end)
                .Select(b => new VolumeProfileMath.IndexRow(b.BarStartUtc, b.Close))
                .ToListAsync(cancellationToken);

        response.Sessions = VolumeProfileMath.Sessions(futures, index, through, count, MinutesOn, today, now);
        if (response.Sessions.Count > 0)
        {
            // One day high on this page and on the footprint's: the bars', and the recorded trades'.
            var traded = await _trades.RangesAsync(contract.Symbol, response.Sessions[0].Date, response.Sessions[^1].Date, cancellationToken);
            foreach (var session in response.Sessions)
            {
                session.NearestSymbol = VolumeProfileMath.ContractOn(listed, key, session.Date)?.Symbol;
                if (!traded.TryGetValue(session.Date, out var range)) continue;
                session.DayHigh = Math.Max(session.DayHigh, range.HighPaise / 100m);
                session.DayLow = Math.Min(session.DayLow, range.LowPaise / 100m);
            }
        }
        else
            response.Reason = $"No one-minute bars of {contract.Symbol.Replace("NSE:", string.Empty)} were recorded in the sessions up to {through:dd MMM yyyy}.";
        return response;
    }
}
