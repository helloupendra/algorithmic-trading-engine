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
/// <see cref="VolumeProfileMath.Sessions"/>; and the volume zones at one moment,
/// from the same bars, by <see cref="VolumeZones"/>.
/// </summary>
/// <remarks>Read-only. Kept 4 seconds while the last session is today (the page asks every 5), two hours once it is past.</remarks>
public sealed class VolumeProfileReader
{
    private static readonly TimeSpan TodayFor = TimeSpan.FromSeconds(4);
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

        var listed = await ListedAsync(key, from, cancellationToken);
        if (VolumeProfileMath.ContractOn(listed, key, through) is not { } contract)
        {
            response.Reason = $"No NSE future of {key} is listed for {through:dd MMM yyyy}, so there is no volume to profile.";
            return response;
        }

        int MinutesOn(DateOnly d) => MinutesOf(contract, d);
        var start = IstTime.FromIst(from.ToDateTime(new TimeOnly(9, 15)));
        var end = IstTime.FromIst(through.ToDateTime(new TimeOnly(9, 15))).AddMinutes(MinutesOn(through));
        response.Live = through == today && now >= IstTime.FromIst(today.ToDateTime(new TimeOnly(9, 15))) && now < end;

        var futures = await FuturesAsync(contract.Symbol, start, end, cancellationToken);
        var index = await IndexAsync(key, start, end, cancellationToken);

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

    /// <summary>What to read zones for. <paramref name="Symbol"/> null: the future the page reads for that day.</summary>
    /// <param name="At">IST clock on the day; null for now on a day that is on, and for its close once it is over.</param>
    public sealed record ZonesQuery(string Underlying, DateOnly? Day, string? Symbol, TimeOnly? At, string Mode, int Timeframe, int Candles);

    /// <summary>
    /// The volume zones at one moment, from minutes that had closed by then. The
    /// contract is one that was listed that day; its last days before it became the
    /// near one count too, thinner as they were.
    /// </summary>
    public async Task<VolumeZonesResponse> GetZonesAsync(ZonesQuery query, CancellationToken cancellationToken = default)
    {
        string key = query.Underlying.Trim().ToUpperInvariant();
        var now = _time.GetUtcNow().UtcDateTime;
        var today = IstTime.DateOf(now);
        var day = query.Day ?? today;

        string cacheKey = $"volume-zones:{key}:{day:yyyy-MM-dd}:{query.Symbol}:{query.At:HHmm}:{query.Mode}:{query.Timeframe}:{query.Candles}";
        if (_cache is not null && _cache.TryGetValue(cacheKey, out VolumeZonesResponse? cached) && cached is not null)
            return cached;

        var response = await ReadZonesAsync(query, key, day, now, cancellationToken);
        _cache?.Set(cacheKey, response, day >= today ? TodayFor : PastFor);
        return response;
    }

    private async Task<VolumeZonesResponse> ReadZonesAsync(ZonesQuery query, string key, DateOnly day, DateTime now, CancellationToken cancellationToken)
    {
        var response = new VolumeZonesResponse
        {
            Underlying = key, Day = day, Mode = query.Mode, TimeframeMinutes = query.Timeframe, CandlesAsked = query.Candles, Rows = new VolumeZones.Rules().Rows,
        };
        var listed = await ListedAsync(key, day, cancellationToken);
        var contract = query.Symbol is null ? VolumeProfileMath.ContractOn(listed, key, day) : listed.FirstOrDefault(c => c.Symbol == query.Symbol);
        if (contract is null)
        {
            response.Reason = query.Symbol is null
                ? $"No NSE future of {key} is listed for {day:dd MMM yyyy}, so there is no volume to read."
                : $"{query.Symbol} is not a future of {key} that was listed on {day:dd MMM yyyy}.";
            return response;
        }
        response.FutureSymbol = contract.Symbol;
        int MinutesOn(DateOnly d) => MinutesOf(contract, d);

        var close = IstTime.FromIst(day.ToDateTime(new TimeOnly(9, 15))).AddMinutes(MinutesOn(day));
        var asOf = query.At is { } at ? IstTime.FromIst(day.ToDateTime(at)) : close;
        if (asOf > close) asOf = close;
        if (asOf > now) asOf = now;

        // Enough calendar days for the candles asked, past weekends and holidays.
        int sessions = query.Mode == VolumeZones.Session ? 1 : query.Candles * query.Timeframe / VolumeProfileMath.CashMinutes + 2;
        var start = IstTime.FromIst(day.AddDays(-(sessions * 7 / 5 + 8)).ToDateTime(new TimeOnly(9, 15)));
        var futures = await FuturesAsync(contract.Symbol, start, asOf, cancellationToken);
        var (minutes, candles) = VolumeZones.Window(futures, query.Mode, day, query.Timeframe, query.Candles, MinutesOn, asOf);
        response.Candles = candles;
        if (minutes.Count == 0)
        {
            response.Reason = query.Mode == VolumeZones.Session
                ? $"Nothing of {day:dd MMM} had traded by then, so its own profile is empty."
                : $"No one-minute bars of {contract.Symbol.Replace("NSE:", string.Empty)} were recorded by then.";
            return response;
        }

        var last = minutes[^1];
        response.FromUtc = DateTime.SpecifyKind(minutes[0].BarStartUtc, DateTimeKind.Utc);
        response.AsOfUtc = DateTime.SpecifyKind(last.BarStartUtc, DateTimeKind.Utc).AddMinutes(1);
        response.Price = last.Close;
        var lastDay = IstTime.DateOf(DateTime.SpecifyKind(last.BarStartUtc, DateTimeKind.Utc));
        var index = await IndexAsync(key, IstTime.StartOfDayUtc(lastDay), response.AsOfUtc.Value, cancellationToken);
        response.Basis = VolumeProfileMath.Sessions(minutes, index, lastDay, 1, MinutesOn, lastDay, response.AsOfUtc.Value).LastOrDefault()?.Basis;

        if (VolumeZones.Build(minutes, last.Close) is not { } found)
        {
            response.Reason = "Everything traded at one price so far, so there is no profile to read.";
            return response;
        }
        static decimal Paise(double v) => Math.Round((decimal)v, 2);
        response.RowSize = Paise(found.RowSize);
        response.Poc = Paise(found.Poc);
        response.Low = Paise(found.Low);
        response.High = Paise(found.High);
        response.Zones = found.Zones.Select(z => new VolumeZoneResponse
        {
            Label = z.Label, Low = Paise(z.Low), High = Paise(z.High), Peak = Paise(z.Peak), Strength = (int)Math.Round(z.Strength * 100),
            Thickness = Paise(z.High - z.Low), Distance = Paise(z.Distance), Inside = z.Distance == 0,
        }).ToList();
        response.Gaps = found.Gaps.Select(g => new VolumeGapResponse { Low = Paise(g.Low), High = Paise(g.High), Distance = Paise(g.Distance), Inside = g.Distance == 0 }).ToList();
        return response;
    }

    private Task<List<VolumeProfileMath.Contract>> ListedAsync(string key, DateOnly from, CancellationToken cancellationToken) =>
        _db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && i.InstrumentType == "FUT" && i.Underlying == key && i.ExpiryDate != null && i.ExpiryDate >= from)
            .Select(i => new VolumeProfileMath.Contract(i.Symbol, i.ExpiryDate!.Value))
            .ToListAsync(cancellationToken);

    /// <summary>An index future trades to the derivatives' close, and on its expiry day only to the cash close.</summary>
    private int MinutesOf(VolumeProfileMath.Contract contract, DateOnly day)
    {
        var info = _sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", day == contract.Expiry ? "CM" : "FO");
        int minutes = (int)(info.SessionCloseUtc - info.SessionOpenUtc).TotalMinutes;
        return info.IsTradingDay && minutes > 0 ? minutes : VolumeProfileMath.CashMinutes;
    }

    private Task<List<VolumeProfileMath.FutureRow>> FuturesAsync(string symbol, DateTime start, DateTime end, CancellationToken cancellationToken) =>
        _db.LiveBars.AsNoTracking()
            .Where(b => b.Symbol == symbol && b.Resolution == "1m" && b.BarStartUtc >= start && b.BarStartUtc < end)
            .Select(b => new VolumeProfileMath.FutureRow(b.Symbol, b.BarStartUtc, b.Open, b.High, b.Low, b.Close, b.VolumeDelta))
            .ToListAsync(cancellationToken);

    private async Task<List<VolumeProfileMath.IndexRow>> IndexAsync(string key, DateTime start, DateTime end, CancellationToken cancellationToken)
    {
        string symbol = UnderlyingCatalog.SpotSymbolFor(key);
        if (string.IsNullOrEmpty(symbol)) return [];
        return await _db.LiveBars.AsNoTracking()
            .Where(b => b.Symbol == symbol && b.Resolution == "1m" && b.BarStartUtc >= start && b.BarStartUtc < end)
            .Select(b => new VolumeProfileMath.IndexRow(b.BarStartUtc, b.Close))
            .ToListAsync(cancellationToken);
    }
}
