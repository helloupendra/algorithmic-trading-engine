using AlgoTrading.Contracts.OptionChain;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// Reads one session for the flow chart: the index's one-minute bars, the
/// busiest near-month future's volume (and the previous session's, for the
/// first z-scores), and the nearest expiry's chain captures around the money;
/// then hands them to <see cref="OptionFlowMath"/>.
/// </summary>
/// <remarks>
/// Read-only. A session is read once and kept: 4 seconds while it is today (the page asks every 5),
/// two hours once it is over; the three timeframes share the read.
/// </remarks>
public sealed class OptionFlowReader
{
    /// <summary>The chain is read this far either side of spot (a fraction of it): enough for the window and for the walls.</summary>
    public const decimal ChainReach = 0.04m;

    private static readonly TimeSpan TodayFor = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PastFor = TimeSpan.FromHours(2);

    private readonly TradingDbContext _db;
    private readonly IMemoryCache? _cache;
    private readonly TimeProvider _time;

    public OptionFlowReader(TradingDbContext db, IMemoryCache? cache = null, TimeProvider? time = null)
    {
        _db = db;
        _cache = cache;
        _time = time ?? TimeProvider.System;
    }

    private sealed record Session(
        string Underlying,
        DateOnly Date,
        DateTime StartUtc,
        string IndexSymbol,
        List<OptionFlowMath.Bar> Index,
        DateTime? LastBarUtc,
        string? FutureSymbol,
        Dictionary<int, long> FutureVolume,
        Dictionary<int, long> PreviousFutureVolume,
        DateOnly? Expiry,
        List<OptionFlowMath.Minute> Chain,
        DateTime? LastCaptureUtc,
        List<string> Missing);

    public async Task<OptionFlowResponse> GetAsync(string underlying, DateOnly? day, int timeframe, CancellationToken cancellationToken = default)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();
        var now = _time.GetUtcNow().UtcDateTime;
        var today = IstTime.DateOf(now);
        var date = day ?? today;
        if (!OptionFlowMath.Timeframes.Contains(timeframe)) timeframe = 5;

        string cacheKey = $"option-flow:{key}:{date:yyyy-MM-dd}";
        if (_cache is null || !_cache.TryGetValue(cacheKey, out Session? session) || session is null)
        {
            session = await ReadAsync(key, date, cancellationToken);
            _cache?.Set(cacheKey, session, date >= today ? TodayFor : PastFor);
        }

        var response = new OptionFlowResponse
        {
            Underlying = key,
            SessionDate = date,
            ExpiryDate = session.Expiry,
            Timeframe = timeframe,
            ServerUtc = now,
            IndexSymbol = session.IndexSymbol,
            FutureSymbol = session.FutureSymbol,
            LastBarUtc = session.LastBarUtc,
            LastCaptureUtc = session.LastCaptureUtc,
            StrikeWindow = OptionFlowMath.StrikeWindow,
            Reason = session.Missing.Count == 0 ? null : string.Join(" ", session.Missing),
        };
        if (session.Index.Count == 0) return response;

        int elapsed = (int)Math.Floor((now - session.StartUtc).TotalMinutes);
        int through = date < today ? OptionFlowMath.IndexSessionMinutes - 1 : Math.Clamp(elapsed - 1, -1, OptionFlowMath.IndexSessionMinutes - 1);
        response.Live = date == today && elapsed >= 0 && elapsed < OptionFlowMath.IndexSessionMinutes;

        response.DayOpen = session.Index[0].Open;
        var range = session.Index.Where(b => b.Minute < 30).ToList();
        if (range.Count > 0)
        {
            response.OpeningRangeHigh = range.Max(b => b.High);
            response.OpeningRangeLow = range.Min(b => b.Low);
        }

        var previous = OptionFlowMath.SessionCandleVolumes(session.PreviousFutureVolume, timeframe);
        response.Candles = OptionFlowMath.Candles(
            session.Index, session.FutureVolume, previous, session.Chain, timeframe, session.StartUtc, through);
        return response;
    }

    private async Task<Session> ReadAsync(string key, DateOnly date, CancellationToken cancellationToken)
    {
        var start = IstTime.FromIst(date.ToDateTime(new TimeOnly(9, 15)));
        var indexEnd = start.AddMinutes(OptionFlowMath.IndexSessionMinutes);
        var chainEnd = start.AddMinutes(OptionFlowMath.ChainSessionMinutes);
        var missing = new List<string>();

        // The index.
        string indexSymbol = UnderlyingCatalog.SpotSymbolFor(key);
        var indexRows = string.IsNullOrEmpty(indexSymbol)
            ? []
            : await _db.LiveBars.AsNoTracking()
                .Where(b => b.Symbol == indexSymbol && b.Resolution == "1m" && b.BarStartUtc >= start && b.BarStartUtc < indexEnd)
                .OrderBy(b => b.BarStartUtc)
                .Select(b => new { b.BarStartUtc, b.Open, b.High, b.Low, b.Close })
                .ToListAsync(cancellationToken);
        var index = indexRows
            .Select(b => new OptionFlowMath.Bar(MinuteOf(b.BarStartUtc, start), b.Open, b.High, b.Low, b.Close))
            .ToList();
        if (index.Count == 0) missing.Add($"No one-minute bars of {key} were recorded on this day.");

        // The future: of the near contracts, the one that traded most.
        var contracts = await _db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && i.InstrumentType == "FUT" && i.Underlying == key && i.ExpiryDate != null && i.ExpiryDate >= date)
            .OrderBy(i => i.ExpiryDate)
            .Select(i => i.Symbol)
            .Take(2)
            .ToListAsync(cancellationToken);
        string? future = null;
        var futureVolume = new Dictionary<int, long>();
        foreach (var symbol in contracts)
        {
            var volumes = await MinuteVolumesAsync(symbol, start, indexEnd, cancellationToken);
            if (volumes.Count > 0 && volumes.Values.Sum() > futureVolume.Values.Sum())
            {
                future = symbol;
                futureVolume = volumes;
            }
        }
        var previousVolume = new Dictionary<int, long>();
        if (future is null) missing.Add("No futures volume was recorded on this day, so the volume points are not scored.");
        else
        {
            var before = await _db.LiveBars.AsNoTracking()
                .Where(b => b.Symbol == future && b.Resolution == "1m" && b.BarStartUtc < start && b.BarStartUtc >= start.AddDays(-10))
                .MaxAsync(b => (DateTime?)b.BarStartUtc, cancellationToken);
            if (before is { } last)
            {
                var previousStart = IstTime.FromIst(IstTime.DateOf(DateTime.SpecifyKind(last, DateTimeKind.Utc)).ToDateTime(new TimeOnly(9, 15)));
                previousVolume = await MinuteVolumesAsync(future, previousStart, previousStart.AddMinutes(OptionFlowMath.IndexSessionMinutes), cancellationToken);
            }
        }

        // The chain: the nearest expiry priced on the day, around the money.
        var expiry = await _db.OptionChainMinutes.AsNoTracking()
            .Where(m => m.Underlying == key && m.MinuteUtc >= start && m.MinuteUtc < chainEnd && m.ExpiryDate >= date)
            .MinAsync(m => (DateOnly?)m.ExpiryDate, cancellationToken);
        var chain = new List<OptionFlowMath.Minute>();
        DateTime? lastCapture = null;
        if (expiry is { } e)
        {
            var rows = await _db.OptionChainSnapshots.AsNoTracking()
                .Where(x => x.Underlying == key && x.ExpiryDate == e && x.CapturedUtc >= start && x.CapturedUtc < chainEnd
                            && x.StrikePrice >= x.SpotPrice * (1 - ChainReach) && x.StrikePrice <= x.SpotPrice * (1 + ChainReach))
                .Select(x => new { x.CapturedUtc, x.StrikePrice, x.OptionType, x.SpotPrice, x.OpenInterest, x.Volume, x.Delta })
                .ToListAsync(cancellationToken);

            // One capture a minute: the last one in it.
            var captures = rows
                .GroupBy(r => r.CapturedUtc)
                .Select(g => new OptionFlowMath.Capture(
                    MinuteOf(g.Key, start),
                    DateTime.SpecifyKind(g.Key, DateTimeKind.Utc),
                    g.First().SpotPrice,
                    g.Select(r => new OptionFlowMath.Leg(
                        r.StrikePrice,
                        string.Equals(r.OptionType, "CE", StringComparison.OrdinalIgnoreCase),
                        r.OpenInterest,
                        r.Volume,
                        r.Delta is { } d ? (double)d : null)).ToList()))
                .Where(c => c.Minute is >= 0 and < OptionFlowMath.ChainSessionMinutes)
                .GroupBy(c => c.Minute)
                .Select(g => g.OrderBy(c => c.CapturedUtc).Last())
                .OrderBy(c => c.CapturedUtc)
                .ToList();

            if (captures.Count > 0)
            {
                decimal step = OptionFlowMath.StrikeStep(rows.Select(r => r.StrikePrice));
                chain = OptionFlowMath.Minutes(captures, step);
                lastCapture = captures[^1].CapturedUtc;
            }
        }
        if (chain.Count == 0) missing.Add("The option chain was not recorded on this day.");

        return new Session(
            key, date, start, indexSymbol, index,
            indexRows.Count > 0 ? DateTime.SpecifyKind(indexRows[^1].BarStartUtc, DateTimeKind.Utc) : null,
            future, futureVolume, previousVolume, expiry, chain, lastCapture, missing);
    }

    private async Task<Dictionary<int, long>> MinuteVolumesAsync(string symbol, DateTime start, DateTime end, CancellationToken cancellationToken)
    {
        var rows = await _db.LiveBars.AsNoTracking()
            .Where(b => b.Symbol == symbol && b.Resolution == "1m" && b.BarStartUtc >= start && b.BarStartUtc < end)
            .Select(b => new { b.BarStartUtc, b.VolumeDelta })
            .ToListAsync(cancellationToken);
        return rows
            .Select(r => (Minute: MinuteOf(r.BarStartUtc, start), r.VolumeDelta))
            .Where(r => r.Minute is >= 0 and < OptionFlowMath.IndexSessionMinutes)
            .GroupBy(r => r.Minute)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.VolumeDelta));
    }

    private static int MinuteOf(DateTime utc, DateTime startUtc)
        => (int)Math.Floor((DateTime.SpecifyKind(utc, DateTimeKind.Utc) - startUtc).TotalMinutes);
}
