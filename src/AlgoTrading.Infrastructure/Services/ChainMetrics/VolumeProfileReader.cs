using AlgoTrading.Contracts.OptionChain;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// Reads the volume profile page's sessions: the near futures' one-minute bars
/// and the index's closes over the last few sessions, handed to
/// <see cref="VolumeProfileMath.Sessions"/>.
/// </summary>
/// <remarks>Read-only. Kept 15 seconds while the last session is today, two hours once it is past.</remarks>
public sealed class VolumeProfileReader
{
    private static readonly TimeSpan TodayFor = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PastFor = TimeSpan.FromHours(2);

    private readonly TradingDbContext _db;
    private readonly IMemoryCache? _cache;
    private readonly TimeProvider _time;

    public VolumeProfileReader(TradingDbContext db, IMemoryCache? cache = null, TimeProvider? time = null)
    {
        _db = db;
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
        var start = IstTime.FromIst(from.ToDateTime(new TimeOnly(9, 15)));
        var end = IstTime.FromIst(through.ToDateTime(new TimeOnly(9, 15))).AddMinutes(VolumeProfileMath.SessionMinutes);

        var response = new VolumeProfileResponse { Underlying = key, ThroughDate = through, ServerUtc = now };
        var todayStart = IstTime.FromIst(today.ToDateTime(new TimeOnly(9, 15)));
        response.Live = through == today && now >= todayStart && now < todayStart.AddMinutes(VolumeProfileMath.SessionMinutes);

        // The near contracts over the window (a month's roll falls inside it now and then).
        var contracts = await _db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && i.InstrumentType == "FUT" && i.Underlying == key && i.ExpiryDate != null && i.ExpiryDate >= from)
            .OrderBy(i => i.ExpiryDate)
            .Select(i => i.Symbol)
            .Take(3)
            .ToListAsync(cancellationToken);
        if (contracts.Count == 0)
        {
            response.Reason = $"No NSE futures of {key} are listed, so there is no volume to profile.";
            return response;
        }

        var futures = await _db.LiveBars.AsNoTracking()
            .Where(b => contracts.Contains(b.Symbol) && b.Resolution == "1m" && b.BarStartUtc >= start && b.BarStartUtc < end)
            .Select(b => new VolumeProfileMath.FutureRow(b.Symbol, b.BarStartUtc, b.Open, b.High, b.Low, b.Close, b.VolumeDelta))
            .ToListAsync(cancellationToken);

        string indexSymbol = UnderlyingCatalog.SpotSymbolFor(key);
        var index = string.IsNullOrEmpty(indexSymbol)
            ? []
            : await _db.LiveBars.AsNoTracking()
                .Where(b => b.Symbol == indexSymbol && b.Resolution == "1m" && b.BarStartUtc >= start && b.BarStartUtc < end)
                .Select(b => new VolumeProfileMath.IndexRow(b.BarStartUtc, b.Close))
                .ToListAsync(cancellationToken);

        response.Sessions = VolumeProfileMath.Sessions(futures, index, through, count, today, now);
        if (response.Sessions.Count == 0)
            response.Reason = $"No one-minute bars of the {key} future were recorded in the sessions up to {through:dd MMM yyyy}.";
        return response;
    }
}
