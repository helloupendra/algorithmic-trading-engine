using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.OptionChain;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services.OptionHistory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The views over <c>option_chain_minutes</c>: the smile, the term structure and
/// the ATM IV through a day; open interest by strike and minute; the straddle
/// band; and what a day's recording is missing.
/// </summary>
/// <remarks>
/// Each is a range read on the table's key (underlying, expiry, minute), and the
/// summary reads leave the per-strike arrays behind. The gap report reads the
/// snapshot table itself, the recorder's own record, through its (underlying,
/// expiry, time) index: one day of one expiry.
/// </remarks>
public sealed class ChainMetricsReader
{
    /// <summary>How long a recorder may go quiet in an open session before the page calls it stalled (the chain page's own warning).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    /// <summary>The most strikes either side of the day's spot range the heat-map shows.</summary>
    public const int MaxHeatmapMargin = 30;

    private readonly TradingDbContext _db;
    private readonly OptionChainService _chain;
    private readonly IMarketSessionService? _sessions;
    private readonly ILotSizeResolver? _lotSizes;
    private readonly IMemoryCache? _cache;
    private readonly IndexOptionHistory? _history;
    private readonly TimeProvider _time;

    public ChainMetricsReader(
        TradingDbContext db,
        OptionChainService chain,
        IMarketSessionService? sessions = null,
        ILotSizeResolver? lotSizes = null,
        IMemoryCache? cache = null,
        IndexOptionHistory? history = null,
        TimeProvider? time = null)
    {
        _db = db;
        _chain = chain;
        _sessions = sessions;
        _lotSizes = lotSizes;
        _cache = cache;
        _history = history;
        _time = time ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------
    // Volatility: smile, term structure, the day's ATM IV
    // ------------------------------------------------------------------

    public async Task<ChainVolatilityResponse> GetVolatilityAsync(
        string underlying, DateOnly? expiry, DateTime? asOfUtc, CancellationToken cancellationToken = default)
    {
        string key = Normalize(underlying);
        var now = _time.GetUtcNow().UtcDateTime;
        var clock = asOfUtc ?? now;
        var response = new ChainVolatilityResponse { Underlying = key, ServerUtc = now, LotSize = await LotSizeAsync(key, cancellationToken) };

        var expiryToRead = expiry ?? await NearestPricedExpiryAsync(key, clock, cancellationToken);
        if (expiryToRead is not { } e) return response;
        response.ExpiryDate = e;

        var row = await _db.OptionChainMinutes.AsNoTracking()
            .Where(m => m.Underlying == key && m.ExpiryDate == e && m.MinuteUtc <= clock)
            .OrderByDescending(m => m.MinuteUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null) return response;

        response.Minute = Summary(row);
        var day = IstTime.DateOf(row.MinuteUtc);
        response.SessionDate = day;

        for (int i = 0; i < row.Strikes.Length; i++)
        {
            response.Smile.Add(new ChainSmileStrikeResponse
            {
                Strike = row.Strikes[i],
                Iv = At(row.Iv, i),
                CallIv = At(row.CallIv, i),
                PutIv = At(row.PutIv, i),
                CallVendorIv = At(row.CallVendorIv, i),
                PutVendorIv = At(row.PutVendorIv, i),
                CallPrice = At(row.CallPrice, i),
                PutPrice = At(row.PutPrice, i),
                CallDelta = At(row.CallDelta, i),
                PutDelta = At(row.PutDelta, i),
                Gamma = At(row.Gamma, i),
                Vega = At(row.Vega, i),
                Theta = At(row.Theta, i),
                CallOi = At(row.CallOi, i),
                PutOi = At(row.PutOi, i),
            });
        }

        var dayStart = IstTime.StartOfDayUtc(day);
        var through = row.MinuteUtc;
        response.Day = await SummariesAsync(
            _db.OptionChainMinutes.AsNoTracking()
                .Where(m => m.Underlying == key && m.ExpiryDate == e && m.MinuteUtc >= dayStart && m.MinuteUtc <= through),
            cancellationToken);

        // The term structure: each expiry's newest minute that day, by the same clock.
        var newestByExpiry = await _db.OptionChainMinutes.AsNoTracking()
            .Where(m => m.Underlying == key && m.MinuteUtc >= dayStart && m.MinuteUtc <= clock)
            .GroupBy(m => m.ExpiryDate)
            .Select(g => new { Expiry = g.Key, Minute = g.Max(m => m.MinuteUtc) })
            .ToListAsync(cancellationToken);
        foreach (var point in newestByExpiry.OrderBy(x => x.Expiry))
        {
            var minute = await SummariesAsync(
                _db.OptionChainMinutes.AsNoTracking()
                    .Where(m => m.Underlying == key && m.ExpiryDate == point.Expiry && m.MinuteUtc == point.Minute),
                cancellationToken);
            if (minute.Count == 0) continue;
            var m = minute[0];
            response.Term.Add(new ChainTermPointResponse
            {
                ExpiryDate = point.Expiry,
                MinuteUtc = m.MinuteUtc,
                DaysToExpiry = m.DaysToExpiry,
                Forward = m.Forward,
                ForwardBasis = m.ForwardBasis,
                AtmStrike = m.AtmStrike,
                AtmIv = m.AtmIv,
                VendorAtmIv = m.VendorAtmIv,
                StraddlePrice = m.StraddlePrice,
                Skew25 = m.Skew25,
                Source = m.Source,
            });
        }

        return response;
    }

    // ------------------------------------------------------------------
    // Open interest by strike and minute
    // ------------------------------------------------------------------

    public async Task<ChainHeatmapResponse> GetHeatmapAsync(
        string underlying, DateOnly? expiry, DateOnly? day, int margin, CancellationToken cancellationToken = default)
    {
        string key = Normalize(underlying);
        var now = _time.GetUtcNow().UtcDateTime;
        var session = day ?? await NewestPricedDayAsync(key, cancellationToken) ?? IstTime.DateOf(now);
        var response = new ChainHeatmapResponse
        {
            Underlying = key,
            SessionDate = session,
            ServerUtc = now,
            LotSize = await LotSizeAsync(key, cancellationToken),
        };

        var dayStart = IstTime.StartOfDayUtc(session);
        var dayEnd = IstTime.StartOfDayUtc(session.AddDays(1));
        var expiryToRead = expiry ?? await NearestPricedExpiryAsync(key, dayEnd.AddSeconds(-1), cancellationToken, session);
        if (expiryToRead is not { } e) return response;
        response.ExpiryDate = e;

        var rows = await _db.OptionChainMinutes.AsNoTracking()
            .Where(m => m.Underlying == key && m.ExpiryDate == e && m.MinuteUtc >= dayStart && m.MinuteUtc < dayEnd)
            .OrderBy(m => m.MinuteUtc)
            .Select(m => new { m.MinuteUtc, m.Source, m.SpotPrice, m.Forward, m.Strikes, m.CallOi, m.PutOi, m.CallOiChange, m.PutOiChange })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return response;

        // The strikes the day's price visited, and a margin either side.
        var all = rows.SelectMany(r => r.Strikes).Distinct().Order().ToList();
        double step = StrikeStep(all);
        double low = (double)rows.Min(r => r.SpotPrice) - Math.Clamp(margin, 1, MaxHeatmapMargin) * step;
        double high = (double)rows.Max(r => r.SpotPrice) + Math.Clamp(margin, 1, MaxHeatmapMargin) * step;
        response.Strikes = all.Where(k => k >= low && k <= high).ToList();
        var index = response.Strikes.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i);

        foreach (var r in rows)
        {
            var column = new ChainHeatmapColumnResponse
            {
                MinuteUtc = DateTime.SpecifyKind(r.MinuteUtc, DateTimeKind.Utc),
                Source = r.Source,
                SpotPrice = r.SpotPrice,
                Forward = r.Forward,
                CallOi = Empty(response.Strikes.Count),
                PutOi = Empty(response.Strikes.Count),
                CallOiChange = Empty(response.Strikes.Count),
                PutOiChange = Empty(response.Strikes.Count),
            };
            for (int i = 0; i < r.Strikes.Length; i++)
            {
                if (!index.TryGetValue(r.Strikes[i], out int at)) continue;
                column.CallOi[at] = At(r.CallOi, i);
                column.PutOi[at] = At(r.PutOi, i);
                column.CallOiChange[at] = At(r.CallOiChange, i);
                column.PutOiChange[at] = At(r.PutOiChange, i);
            }
            response.Columns.Add(column);
        }

        return response;
    }

    // ------------------------------------------------------------------
    // The straddle band
    // ------------------------------------------------------------------

    public async Task<StraddleBandResponse> GetBandAsync(string underlying, DateOnly? day, CancellationToken cancellationToken = default)
    {
        string key = Normalize(underlying);
        var now = _time.GetUtcNow().UtcDateTime;
        var session = day ?? IstTime.DateOf(now);
        var response = new StraddleBandResponse { Underlying = key, Date = session, Multiple = StraddleBand.Multiple };

        var setAtUtc = IstTime.FromIst(session.ToDateTime(StraddleBand.SetAt));
        if (now < setAtUtc)
        {
            response.State = "pending";
            response.Reason = "The band is set from the 09:30 IST straddle.";
            return response;
        }

        var expiry = await NearestPricedExpiryAsync(key, setAtUtc, cancellationToken, session);
        response.ExpiryDate = expiry;
        if (expiry is not { } e)
        {
            response.Reason = "No priced chain minute on this day.";
            return response;
        }

        // The last capture at or before 09:30, as the study read it, no older than five minutes.
        var windowStart = setAtUtc.AddMinutes(-5);
        var row = await RowsAsync(
            _db.OptionChainMinutes.AsNoTracking()
                .Where(m => m.Underlying == key && m.ExpiryDate == e && m.CapturedUtc <= setAtUtc && m.CapturedUtc > windowStart)
                .OrderByDescending(m => m.CapturedUtc)
                .Take(1),
            cancellationToken);
        if (row.Count == 0)
        {
            response.Reason = "The chain was not recorded between 09:25 and 09:30 IST.";
            return response;
        }

        var reading = row[0];
        response.SetAtUtc = reading.CapturedUtc;
        response.Source = reading.Source;

        string spotSymbol = UnderlyingCatalog.SpotSymbolFor(key);
        var barStart = setAtUtc.AddMinutes(-1);
        var bar = string.IsNullOrEmpty(spotSymbol) ? null : await _db.LiveBars.AsNoTracking()
            .Where(b => b.Symbol == spotSymbol && b.Resolution == "1m" && b.BarStartUtc == barStart)
            .Select(b => (decimal?)b.Close)
            .FirstOrDefaultAsync(cancellationToken);
        decimal spotAtSet = bar is > 0m ? bar.Value : reading.SpotPrice;
        response.SpotAtSet = spotAtSet;
        response.SpotBasis = bar is > 0m ? "bar" : "capture";

        // The straddle at the strike nearest the index at 09:30, at its last
        // trades in that capture, as the study read it: on 7 Dec the index
        // closed 09:29 at 25,721.30 while the 09:29:29 capture's spot said
        // 25,741.95, and the study's straddle is the 25,700 one (239.85), not
        // the 25,750. A minute filled from the option history has no capture
        // to read; its own straddle stands.
        var exact = await StraddleAtAsync(key, e, reading.CapturedUtc, spotAtSet, cancellationToken);
        response.AtmStrike = exact?.Strike ?? reading.SpotAtmStrike;
        response.Straddle = exact?.Straddle ?? reading.StraddleLtp;
        if (response.Straddle is not > 0m)
        {
            response.Reason = "The 09:30 capture has no last trade on both sides of the ATM strike.";
            return response;
        }

        string exchange = OptionChainService.ExchangeOf(key, new OptionChainResponse());
        int sessions = StraddleBand.SessionsToExpiry(session, e, d => IsTradingDay(exchange, d));
        var band = StraddleBand.From(spotAtSet, response.Straddle.Value, sessions);
        if (band is not { } b) return response;

        response.State = "set";
        response.Reason = null;
        response.SessionsToExpiry = sessions;
        response.ExpectedMove = Math.Round(b.ExpectedMove, 2);
        response.Upper = Math.Round(b.Upper, 2);
        response.Lower = Math.Round(b.Lower, 2);
        response.ExpiryDay = sessions == 0;
        if (response.ExpiryDay)
        {
            response.WideMultiple = StraddleBand.ExpiryDayMultiple;
            response.WideUpper = b.WideUpper is { } wu ? Math.Round(wu, 2) : null;
            response.WideLower = b.WideLower is { } wl ? Math.Round(wl, 2) : null;
        }

        response.BreakMultiple = response.ExpiryDay ? response.WideMultiple : response.Multiple;
        response.BreakUpper = response.ExpiryDay ? response.WideUpper : response.Upper;
        response.BreakLower = response.ExpiryDay ? response.WideLower : response.Lower;

        if (!string.IsNullOrEmpty(spotSymbol))
        {
            // The rest of the cash session, as the study measured it: the index
            // stops at 15:30, and a bar after it is the closing auction's print.
            var sessionEnd = IstTime.FromIst(session.ToDateTime(EquityMarketHours.CashClose));
            var bars = _db.LiveBars.AsNoTracking()
                .Where(x => x.Symbol == spotSymbol && x.Resolution == "1m" && x.BarStartUtc >= setAtUtc && x.BarStartUtc < sessionEnd);
            var range = await bars
                .GroupBy(x => 1)
                .Select(g => new { High = g.Max(x => x.High), Low = g.Min(x => x.Low), Last = g.Max(x => x.BarStartUtc) })
                .FirstOrDefaultAsync(cancellationToken);
            if (range is not null)
            {
                response.HighSinceSet = range.High;
                response.LowSinceSet = range.Low;
                response.BarsThroughUtc = DateTime.SpecifyKind(range.Last, DateTimeKind.Utc).AddMinutes(1);

                if (response.BreakUpper is { } up && range.High >= up)
                    response.BrokeAboveUtc = await FirstBarAsync(bars.Where(x => x.High >= up), cancellationToken);
                if (response.BreakLower is { } down && range.Low <= down)
                    response.BrokeBelowUtc = await FirstBarAsync(bars.Where(x => x.Low <= down), cancellationToken);
            }
        }

        return response;
    }

    /// <summary>
    /// In one capture, the strike nearest <paramref name="spot"/> (the lower on a
    /// tie, as the chain marks it) and its call plus put at their last trades;
    /// null when the capture is not stored or a side has not traded.
    /// </summary>
    private async Task<(decimal Strike, decimal Straddle)?> StraddleAtAsync(
        string key, DateOnly expiry, DateTime capturedUtc, decimal spot, CancellationToken cancellationToken)
    {
        decimal reach = spot * 0.03m;
        var legs = await _db.OptionChainSnapshots.AsNoTracking()
            .Where(x => x.Underlying == key && x.ExpiryDate == expiry && x.CapturedUtc == capturedUtc
                        && x.StrikePrice >= spot - reach && x.StrikePrice <= spot + reach)
            .Select(x => new { x.StrikePrice, x.OptionType, x.LastTradedPrice })
            .ToListAsync(cancellationToken);
        if (legs.Count == 0) return null;

        var atm = OptionChainAnalytics.AtTheMoney(legs.Select(l => l.StrikePrice).Distinct().ToList(), spot);
        if (atm is not { } strike) return null;
        decimal? call = legs.FirstOrDefault(l => l.StrikePrice == strike && string.Equals(l.OptionType, "CE", StringComparison.OrdinalIgnoreCase))?.LastTradedPrice;
        decimal? put = legs.FirstOrDefault(l => l.StrikePrice == strike && string.Equals(l.OptionType, "PE", StringComparison.OrdinalIgnoreCase))?.LastTradedPrice;
        return call is > 0m && put is > 0m ? (strike, call.Value + put.Value) : null;
    }

    private static async Task<DateTime?> FirstBarAsync(IQueryable<LiveBar> bars, CancellationToken cancellationToken)
    {
        var start = await bars.OrderBy(x => x.BarStartUtc).Select(x => (DateTime?)x.BarStartUtc).FirstOrDefaultAsync(cancellationToken);
        return start is { } s ? DateTime.SpecifyKind(s, DateTimeKind.Utc) : null;
    }

    // ------------------------------------------------------------------
    // What the recording is missing
    // ------------------------------------------------------------------

    public async Task<ChainGapsResponse> GetGapsAsync(string underlying, DateOnly? day, CancellationToken cancellationToken = default)
    {
        string key = Normalize(underlying);
        var now = _time.GetUtcNow().UtcDateTime;
        var today = IstTime.DateOf(now);
        var session = day ?? today;

        // A closed day is read once; today at most every half minute, however
        // many tabs show the banner (each read groups the day's captures).
        var cacheKey = ("chain-gaps", key, session);
        if (session <= today && _cache is not null && _cache.TryGetValue(cacheKey, out ChainGapsResponse? kept) && kept is not null)
            return kept;

        string exchange = OptionChainService.ExchangeOf(key, new OptionChainResponse());
        var response = new ChainGapsResponse
        {
            Underlying = key,
            Date = session,
            ServerUtc = now,
            IsTradingDay = IsTradingDay(exchange, session),
            MarketOpen = session == today && IsOpen(exchange, now),
        };

        var expiry = await _chain.NearestRecordedExpiryAsync(key, session, IstTime.EndOfDayUtc(session), cancellationToken)
                     ?? await CalendarExpiryAsync(key, session, cancellationToken);
        response.ExpiryDate = expiry;

        var openUtc = IstTime.FromIst(session.ToDateTime(EquityMarketHours.Open));
        bool index = UnderlyingCatalog.IsIndex(key);
        var closeUtc = expiry == session
            ? ExpiryClock.ExpiryUtc(session, index)
            : IstTime.FromIst(session.ToDateTime(EquityMarketHours.DerivativesCloseOn(session)));
        if (response.IsTradingDay)
        {
            response.SessionOpenUtc = openUtc;
            response.SessionCloseUtc = closeUtc;
        }

        var captures = new List<(DateTime, int)>();
        if (expiry is { } e)
        {
            var dayStart = IstTime.StartOfDayUtc(session);
            var dayEnd = IstTime.StartOfDayUtc(session.AddDays(1));
            var stamps = await _db.OptionChainSnapshots.AsNoTracking()
                .Where(x => x.Underlying == key && x.ExpiryDate == e && x.CapturedUtc >= dayStart && x.CapturedUtc < dayEnd)
                .GroupBy(x => x.CapturedUtc)
                .Select(g => new { At = g.Key, Strikes = g.Select(x => x.StrikePrice).Distinct().Count() })
                .ToListAsync(cancellationToken);
            captures = stamps.Select(s => (DateTime.SpecifyKind(s.At, DateTimeKind.Utc), s.Strikes)).ToList();

            var history = await _db.OptionChainMinutes.AsNoTracking()
                .Where(m => m.Underlying == key && m.ExpiryDate == e && m.MinuteUtc >= dayStart && m.MinuteUtc < dayEnd
                            && m.Source == OptionChainMinute.HistorySource)
                .Select(m => m.MinuteUtc)
                .ToListAsync(cancellationToken);
            response.HistoryMinutes = history.Count;
            response.HistoryWindows = Runs(history.Select(m => DateTime.SpecifyKind(m, DateTimeKind.Utc)).Order().ToList(), "history");
        }

        response.Captures = captures.Count;
        if (response.IsTradingDay)
        {
            var report = ChainRecordingGaps.Analyse(openUtc, closeUtc, captures, now, StaleAfter);
            response.ExpectedMinutes = report.ExpectedMinutes;
            response.RecordedMinutes = report.RecordedMinutes;
            response.MissingMinutes = report.MissingMinutes;
            response.TypicalStrikes = report.TypicalStrikes;
            response.LastCaptureUtc = report.LastCaptureUtc;
            response.StalledSinceUtc = report.StalledSinceUtc;
            response.Stalled = report.Windows.Any(w => w.Kind == ChainRecordingGaps.Stalled);
            response.Windows = report.Windows
                .Select(w => new ChainGapWindowResponse { Kind = w.Kind, FromUtc = w.FromUtc, ToUtc = w.ToUtc, Minutes = w.Minutes, Strikes = w.Strikes })
                .ToList();
        }
        else if (captures.Count > 0)
        {
            response.LastCaptureUtc = captures.Max(c => c.Item1);
        }

        if (session < today) _cache?.Set(cacheKey, response, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromHours(12) });
        else if (session == today) _cache?.Set(cacheKey, response, TimeSpan.FromSeconds(30));
        return response;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>The nearest expiry with a priced minute on the clock's IST day (or <paramref name="day"/>), at or before the clock.</summary>
    private async Task<DateOnly?> NearestPricedExpiryAsync(string key, DateTime clockUtc, CancellationToken cancellationToken, DateOnly? day = null)
    {
        var session = day ?? IstTime.DateOf(clockUtc);
        var dayStart = IstTime.StartOfDayUtc(session);
        var dayEnd = IstTime.StartOfDayUtc(session.AddDays(1));
        var until = clockUtc < dayEnd ? clockUtc : dayEnd.AddSeconds(-1);

        var expiry = await _db.OptionChainMinutes.AsNoTracking()
            .Where(m => m.Underlying == key && m.ExpiryDate >= session && m.MinuteUtc >= dayStart && m.MinuteUtc <= until)
            .MinAsync(m => (DateOnly?)m.ExpiryDate, cancellationToken);
        if (expiry is not null || day is not null) return expiry;

        // Nothing priced on the clock's day (a weekend, before the open): the
        // newest day priced before it.
        var newest = await _db.OptionChainMinutes.AsNoTracking()
            .Where(m => m.Underlying == key && m.MinuteUtc <= clockUtc)
            .OrderByDescending(m => m.MinuteUtc)
            .Select(m => (DateTime?)m.MinuteUtc)
            .FirstOrDefaultAsync(cancellationToken);
        return newest is { } at ? await NearestPricedExpiryAsync(key, at, cancellationToken, IstTime.DateOf(at)) : null;
    }

    private async Task<DateOnly?> NewestPricedDayAsync(string key, CancellationToken cancellationToken)
    {
        var newest = await _db.OptionChainMinutes.AsNoTracking()
            .Where(m => m.Underlying == key)
            .OrderByDescending(m => m.MinuteUtc)
            .Select(m => (DateTime?)m.MinuteUtc)
            .FirstOrDefaultAsync(cancellationToken);
        return newest is { } at ? IstTime.DateOf(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;
    }

    /// <summary>The nearest expiry by the exchange calendar, for a day the recorder captured nothing on.</summary>
    private async Task<DateOnly?> CalendarExpiryAsync(string key, DateOnly day, CancellationToken cancellationToken)
    {
        if (_history is null || !UnderlyingCatalog.IsIndex(key)) return null;
        var expiries = await _history.ExpiriesAsync(key, cancellationToken);
        return expiries.Where(e => e >= day).Select(e => (DateOnly?)e).FirstOrDefault();
    }

    /// <summary>A summary row with the last-trade straddle the band reads.</summary>
    private sealed record Row(
        DateTime MinuteUtc, DateTime CapturedUtc, string Source, decimal SpotPrice, decimal Forward, string ForwardBasis,
        int ForwardStrikes, double DaysToExpiry, decimal? AtmStrike, float? AtmIv, float? AtmCallIv, float? AtmPutIv,
        float? VendorAtmIv, decimal? StraddlePrice, string? StraddleBasis, decimal? SpotAtmStrike, decimal? StraddleLtp,
        float? Skew25, float? Pcr, decimal? MaxPain, decimal? CallWall, decimal? PutWall, int StrikeCount, int PricedStrikeCount);

    private static async Task<List<ChainMinuteResponse>> SummariesAsync(IQueryable<OptionChainMinute> query, CancellationToken cancellationToken)
        => (await RowsAsync(query, cancellationToken)).Select(ToResponse).ToList();

    private static async Task<List<Row>> RowsAsync(IQueryable<OptionChainMinute> query, CancellationToken cancellationToken)
    {
        var rows = await query
            .Select(m => new Row(
                m.MinuteUtc, m.CapturedUtc, m.Source, m.SpotPrice, m.Forward, m.ForwardBasis, m.ForwardStrikes,
                m.YearsToExpiry * 365.0, m.AtmStrike, m.AtmIv, m.AtmCallIv, m.AtmPutIv, m.VendorAtmIv,
                m.StraddlePrice, m.StraddleBasis, m.SpotAtmStrike, m.SpotStraddleLtp, m.Skew25, m.Pcr, m.MaxPain,
                m.CallWall, m.PutWall, m.StrikeCount, m.PricedStrikeCount))
            .ToListAsync(cancellationToken);
        return rows
            .Select(r => r with
            {
                MinuteUtc = DateTime.SpecifyKind(r.MinuteUtc, DateTimeKind.Utc),
                CapturedUtc = DateTime.SpecifyKind(r.CapturedUtc, DateTimeKind.Utc),
            })
            .OrderBy(r => r.MinuteUtc)
            .ToList();
    }

    private static ChainMinuteResponse ToResponse(Row r) => new()
    {
        MinuteUtc = r.MinuteUtc,
        CapturedUtc = r.CapturedUtc,
        Source = r.Source,
        SpotPrice = r.SpotPrice,
        Forward = r.Forward,
        ForwardBasis = r.ForwardBasis,
        ForwardStrikes = r.ForwardStrikes,
        DaysToExpiry = Math.Round(r.DaysToExpiry, 4),
        AtmStrike = r.AtmStrike,
        AtmIv = r.AtmIv,
        AtmCallIv = r.AtmCallIv,
        AtmPutIv = r.AtmPutIv,
        VendorAtmIv = r.VendorAtmIv,
        StraddlePrice = r.StraddlePrice,
        StraddleBasis = r.StraddleBasis,
        Skew25 = r.Skew25,
        Pcr = r.Pcr,
        MaxPain = r.MaxPain,
        CallWall = r.CallWall,
        PutWall = r.PutWall,
        StrikeCount = r.StrikeCount,
        PricedStrikeCount = r.PricedStrikeCount,
    };

    private static ChainMinuteResponse Summary(OptionChainMinute m) => ToResponse(new Row(
        DateTime.SpecifyKind(m.MinuteUtc, DateTimeKind.Utc), DateTime.SpecifyKind(m.CapturedUtc, DateTimeKind.Utc), m.Source,
        m.SpotPrice, m.Forward, m.ForwardBasis, m.ForwardStrikes, m.YearsToExpiry * 365.0, m.AtmStrike, m.AtmIv, m.AtmCallIv,
        m.AtmPutIv, m.VendorAtmIv, m.StraddlePrice, m.StraddleBasis, m.SpotAtmStrike, m.SpotStraddleLtp, m.Skew25, m.Pcr,
        m.MaxPain, m.CallWall, m.PutWall, m.StrikeCount, m.PricedStrikeCount));

    /// <summary>Consecutive minutes as windows, both ends included.</summary>
    internal static List<ChainGapWindowResponse> Runs(IReadOnlyList<DateTime> sortedMinutes, string kind)
    {
        var windows = new List<ChainGapWindowResponse>();
        ChainGapWindowResponse? run = null;
        foreach (var m in sortedMinutes)
        {
            if (run is not null && (m - run.ToUtc).TotalMinutes <= 1)
            {
                run.ToUtc = m;
                run.Minutes++;
                continue;
            }
            if (run is not null) windows.Add(run);
            run = new ChainGapWindowResponse { Kind = kind, FromUtc = m, ToUtc = m, Minutes = 1 };
        }
        if (run is not null) windows.Add(run);
        return windows;
    }

    /// <summary>The most common gap between neighbouring strikes; 1 when there is none.</summary>
    internal static double StrikeStep(IReadOnlyList<double> sortedStrikes)
    {
        if (sortedStrikes.Count < 2) return 1;
        return sortedStrikes.Zip(sortedStrikes.Skip(1), (a, b) => Math.Round(b - a, 4))
            .Where(d => d > 0)
            .GroupBy(d => d)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .First().Key;
    }

    private async Task<int?> LotSizeAsync(string key, CancellationToken cancellationToken)
    {
        if (_lotSizes is null) return null;
        var lot = await _lotSizes.ResolveForUnderlyingAsync(key, cancellationToken);
        return lot.Source == LotSizeInfo.SourceUnknown ? null : lot.LotSize;
    }

    private bool IsTradingDay(string exchange, DateOnly day)
    {
        if (_sessions is null) return day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        try
        {
            return _sessions.GetSessionInfo(IstTime.MiddayUtc(day), exchange, SegmentOf(exchange)).IsTradingDay;
        }
        catch (NotSupportedException)
        {
            return day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        }
    }

    private bool IsOpen(string exchange, DateTime nowUtc)
    {
        if (_sessions is null) return false;
        try
        {
            return _sessions.IsMarketOpen(nowUtc, exchange, SegmentOf(exchange));
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static string SegmentOf(string exchange) => exchange == "MCX" ? "COM" : "FO";

    private static List<long?> Empty(int count) => Enumerable.Repeat<long?>(null, count).ToList();

    private static T? At<T>(T?[] values, int i) where T : struct => i < values.Length ? values[i] : null;

    private static string Normalize(string? underlying) => (underlying ?? string.Empty).Trim().ToUpperInvariant();
}
