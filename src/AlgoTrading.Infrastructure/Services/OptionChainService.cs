// src/AlgoTrading.Infrastructure/Services/OptionChainService.cs
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.OptionChain;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AlgoTrading.Infrastructure.Services;

/// <summary>
/// Records the option chain, and reads it back as at any moment.
/// </summary>
/// <remarks>
/// Live and replay are the same query with a different clock. That is the whole
/// point of storing a time series rather than a current-value cache: the chain
/// a backtest shows at 10:15 is the chain that was true at 10:15, read the same
/// way the live screen reads "now".
/// </remarks>
public class OptionChainService
{
    /// <summary>What a chain rebuilt from the stored option history is stamped with.</summary>
    public const string HistorySourceKey = "history";

    private readonly OptionHistory.IndexOptionHistory? _optionHistory;
    private readonly TradingDbContext _dbContext;
    private readonly IMarketSessionService? _sessions;
    private readonly ILotSizeResolver? _lotSizes;
    private readonly IMemoryCache? _cache;
    private readonly TimeProvider _time;

    /// <param name="sessions">Needed only by the live view, for the market's open/closed state.</param>
    /// <param name="lotSizes">Needed only by the live view, for the per-lot premium.</param>
    /// <param name="cache">Keeps the list of recorded days between requests; without it each request walks the index again.</param>
    /// <param name="time">The clock the kept list of recorded days is aged by.</param>
    public OptionChainService(
        TradingDbContext dbContext,
        IMarketSessionService? sessions = null,
        ILotSizeResolver? lotSizes = null,
        OptionHistory.IndexOptionHistory? optionHistory = null,
        IMemoryCache? cache = null,
        TimeProvider? time = null)
    {
        _dbContext = dbContext;
        _sessions = sessions;
        _lotSizes = lotSizes;
        _optionHistory = optionHistory;
        _cache = cache;
        _time = time ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------
    // Write
    // ------------------------------------------------------------------

    /// <summary>Stores one poll's worth of strikes, all stamped the same moment.</summary>
    public async Task<int> StoreAsync(
        IReadOnlyList<OptionChainSnapshotRow> rows,
        CancellationToken cancellationToken = default)
    {
        if (rows is null || rows.Count == 0) return 0;

        // One capture time for the batch. The strikes were read together and a
        // chart that spreads them across a few seconds would show open interest
        // stepping strike by strike, which never happens.
        var capturedUtc = Truncate(DateTime.UtcNow);
        var sessionStart = capturedUtc.Date;

        var symbols = rows.Select(x => x.Symbol).Distinct(StringComparer.Ordinal).ToList();

        // What each contract's open interest was when the session began. Carried
        // forward rather than recomputed, because "OI change" means change since
        // the open and finding that row per strike per read would be a scan.
        var openingInterest = await _dbContext.OptionChainSnapshots
            .AsNoTracking()
            .Where(x => symbols.Contains(x.Symbol) && x.CapturedUtc >= sessionStart)
            .GroupBy(x => x.Symbol)
            .Select(g => new { Symbol = g.Key, AtOpen = g.Min(x => x.OpenInterestAtOpen) })
            .ToDictionaryAsync(x => x.Symbol, x => x.AtOpen, StringComparer.Ordinal, cancellationToken);

        // A retry re-sends the same batch; the unique index would reject it, so
        // the duplicates are dropped here rather than thrown.
        var already = await _dbContext.OptionChainSnapshots
            .AsNoTracking()
            .Where(x => symbols.Contains(x.Symbol) && x.CapturedUtc == capturedUtc)
            .Select(x => x.Symbol)
            .ToListAsync(cancellationToken);

        var seen = new HashSet<string>(already, StringComparer.Ordinal);
        var batch = new List<OptionChainSnapshot>(rows.Count);

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Symbol) || !seen.Add(row.Symbol)) continue;

            openingInterest.TryGetValue(row.Symbol, out var atOpen);

            batch.Add(new OptionChainSnapshot
            {
                Underlying = row.Underlying.Trim().ToUpperInvariant(),
                ExpiryDate = row.ExpiryDate,
                StrikePrice = row.StrikePrice,
                OptionType = row.OptionType.Trim().ToUpperInvariant(),
                Symbol = row.Symbol,
                CapturedUtc = capturedUtc,
                SpotPrice = row.SpotPrice,
                LastTradedPrice = row.LastTradedPrice,
                PriceChange = row.PriceChange,
                BidPrice = row.BidPrice,
                AskPrice = row.AskPrice,
                Volume = row.Volume,
                OpenInterest = row.OpenInterest,
                // The broker's previous-day close is the market's own baseline
                // and does not depend on when this poller started. Only when it
                // is absent does the session's first reading stand in.
                OpenInterestAtOpen = row.PreviousDayOpenInterest ?? atOpen ?? row.OpenInterest,
                ImpliedVolatility = row.ImpliedVolatility,
                Delta = row.Delta,
                Gamma = row.Gamma,
                Theta = row.Theta,
                Vega = row.Vega,
                SourceKey = string.IsNullOrWhiteSpace(row.SourceKey) ? "fyers" : row.SourceKey!,
            });
        }

        if (batch.Count == 0) return 0;

        await _dbContext.OptionChainSnapshots.AddRangeAsync(batch, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);
        return batch.Count;
    }

    // ------------------------------------------------------------------
    // Read: the chain
    // ------------------------------------------------------------------

    /// <summary>
    /// The chain as at <paramref name="asOfUtc"/>, or the newest one when null.
    /// </summary>
    public async Task<OptionChainResponse> GetChainAsync(
        string underlying,
        DateOnly? expiry,
        DateTime? asOfUtc,
        CancellationToken cancellationToken = default)
        => (await ReadChainAsync(underlying, expiry, asOfUtc, cancellationToken)).Chain;

    /// <summary>The chain, and which source recorded the capture it was read from.</summary>
    private async Task<(OptionChainResponse Chain, string? SourceKey)> ReadChainAsync(
        string underlying,
        DateOnly? expiry,
        DateTime? asOfUtc,
        CancellationToken cancellationToken)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();

        // One expiry, always: the one asked for, or else the nearest. Never
        // "whatever was captured last", which since later expiries are recorded
        // too is next week's chain one read in five.
        var expiryToRead = expiry ?? await DefaultExpiryAsync(key, asOfUtc, cancellationToken);

        var query = _dbContext.OptionChainSnapshots.AsNoTracking().Where(x => x.Underlying == key);
        if (expiryToRead is not null) query = query.Where(x => x.ExpiryDate == expiryToRead);
        if (asOfUtc is not null) query = query.Where(x => x.CapturedUtc <= asOfUtc);

        // The moment to describe: the most recent capture at or before the clock.
        var momentUtc = await query
            .OrderByDescending(x => x.CapturedUtc)
            .Select(x => (DateTime?)x.CapturedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var response = new OptionChainResponse
        {
            Underlying = key,
            AsOfUtc = momentUtc ?? asOfUtc ?? DateTime.UtcNow,
        };

        if (momentUtc is null)
        {
            // Nothing was recorded then — but for an index the stored option history
            // can say what the chain looked like, which is how a replay of a year
            // before the poller existed still sees open interest and IV.
            var rebuilt = asOfUtc is null || _optionHistory is null
                ? null
                : await _optionHistory.ChainAsync(key, asOfUtc.Value, cancellationToken);
            if (rebuilt is not null && rebuilt.Strikes.Count > 0 && (expiry is null || rebuilt.ExpiryDate == expiry))
                return (rebuilt, HistorySourceKey);

            response.OpenInterestUnavailable = true;
            return (response, null);
        }

        var rows = await query
            .Where(x => x.CapturedUtc == momentUtc)
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            response.OpenInterestUnavailable = true;
            return (response, null);
        }

        // What each contract cost when the session opened.
        //
        // Open interest already carries its own opening value on every row, but
        // price does not — and the build-up reading is meaningless unless both
        // changes are measured from the same instant. Comparing an OI change
        // since 09:15 against a price change since the previous poll would
        // label strikes almost at random.
        //
        // Only needed for rows without the broker's own day change, and it scans
        // the whole session — so it is not paid for when every row carries one
        // (every Dhan capture does). The live view reads this every few seconds.
        var openingPrice = new Dictionary<string, decimal?>(StringComparer.Ordinal);
        if (rows.Any(x => x.PriceChange is null))
        {
            var sessionOpenUtc = momentUtc.Value.Date;
            var capturedExpiry = rows[0].ExpiryDate;
            openingPrice = await _dbContext.OptionChainSnapshots
                .AsNoTracking()
                .Where(x => x.Underlying == key
                            && x.ExpiryDate == capturedExpiry
                            && x.CapturedUtc >= sessionOpenUtc
                            && x.CapturedUtc <= momentUtc)
                .GroupBy(x => x.Symbol)
                .Select(g => new
                {
                    Symbol = g.Key,
                    Open = g.OrderBy(x => x.CapturedUtc).Select(x => x.LastTradedPrice).FirstOrDefault(),
                })
                .ToDictionaryAsync(x => x.Symbol, x => x.Open, StringComparer.Ordinal, cancellationToken);
        }

        response.ExpiryDate = rows[0].ExpiryDate;
        response.SpotPrice = rows[0].SpotPrice;

        foreach (var group in rows.GroupBy(x => x.StrikePrice).OrderBy(g => g.Key))
        {
            var call = group.FirstOrDefault(x => x.OptionType == "CE");
            var put = group.FirstOrDefault(x => x.OptionType == "PE");

            response.Strikes.Add(new OptionChainStrikeResponse
            {
                StrikePrice = group.Key,
                Call = ToLeg(call, Opening(call)),
                Put = ToLeg(put, Opening(put)),
            });
        }

        // Totals, ratios, max pain, heaviest strikes and the ATM row: one
        // implementation, shared with the live view, which re-runs it after
        // bringing strikes up to the second.
        OptionChainLiveView.Summarise(response);

        // Said plainly rather than implied by a column of zeroes: for any period
        // before the poller existed there is price and volume but no OI.
        response.OpenInterestUnavailable = rows.All(x => x.OpenInterest is null or 0);

        return (response, rows[0].SourceKey);

        decimal? Opening(OptionChainSnapshot? row)
            => row is not null && openingPrice.TryGetValue(row.Symbol, out var open) ? open : null;
    }

    private static OptionChainLegResponse? ToLeg(OptionChainSnapshot? row, decimal? priceAtOpen)
    {
        if (row is null) return null;

        long? change = row.OpenInterest is not null && row.OpenInterestAtOpen is not null
            ? row.OpenInterest - row.OpenInterestAtOpen
            : null;

        var leg = new OptionChainLegResponse
        {
            Symbol = row.Symbol,
            LastTradedPrice = row.LastTradedPrice,
            BidPrice = row.BidPrice,
            AskPrice = row.AskPrice,
            Volume = row.Volume,
            OpenInterest = row.OpenInterest,
            OpenInterestChange = change,
            OpenInterestBaseline = row.OpenInterestAtOpen,
            OpenInterestChangePercent = row.OpenInterestAtOpen is > 0 && change is not null
                ? OptionChainAnalytics.ChangePercent(row.OpenInterest ?? 0, row.OpenInterestAtOpen.Value)
                : null,
            // In percent whichever vendor recorded it. Dhan stores a percent, the
            // FYERS poller a fraction, and until 27 Sep 2026 this passed either
            // through: a FYERS chain showed IV "0.1". ChainFlowBuy compares the
            // ATM IV it reads from this response with its session low, so a
            // chain switching source mid-session would have read as a
            // hundredfold move in IV.
            ImpliedVolatility = OptionHistory.OptionMath.IvPercent(
                row.ImpliedVolatility, OptionHistory.OptionMath.ChainSourceStoresPercent(row.SourceKey)),
            Delta = row.Delta,
            Gamma = row.Gamma,
            Theta = row.Theta,
            Vega = row.Vega,
        };

        // The broker's own day-change when it sent one: it is measured from the
        // previous close, like the open-interest baseline, and it is right from
        // the poller's first round. Falling back to "since our first snapshot"
        // only when it is absent.
        if (row.PriceChange is not null)
        {
            leg.PriceChange = row.PriceChange;
            decimal? previousClose = row.LastTradedPrice - row.PriceChange;
            leg.PriceChangePercent = previousClose > 0
                ? row.PriceChange / previousClose * 100m
                : null;
        }
        else if (row.LastTradedPrice is not null && priceAtOpen is not null)
        {
            leg.PriceChange = row.LastTradedPrice - priceAtOpen;
            leg.PriceChangePercent = priceAtOpen > 0
                ? (row.LastTradedPrice - priceAtOpen) / priceAtOpen * 100m
                : null;
        }

        // What the two directions say together. Both measured from the session
        // open, so the reading is about the day rather than about the last poll.
        leg.BuildUp = OptionChainAnalytics
            .Classify(leg.PriceChange ?? 0m, change ?? 0)
            .ToString();

        return leg;
    }

    // ------------------------------------------------------------------
    // Read: the live view
    // ------------------------------------------------------------------

    public const string VixSymbol = "NSE:INDIAVIX-INDEX";

    /// <summary>
    /// The chain as a trader reads it: the newest capture brought up to the
    /// second from fresh live quotes, with the header strip — spot, future, VIX,
    /// support and resistance, totals, lot size and whether the market is open.
    /// </summary>
    /// <param name="asOfUtc">
    /// The replay clock. When set, snapshots only: the live quote table
    /// describes now, not the moment being replayed.
    /// </param>
    public async Task<OptionChainResponse> GetViewAsync(
        string underlying,
        DateOnly? expiry,
        DateTime? asOfUtc,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.UtcNow;
        bool replay = asOfUtc is not null;
        var (chain, snapshotSource) = await ReadChainAsync(underlying, expiry, asOfUtc, cancellationToken);
        string key = chain.Underlying;
        bool captured = chain.Strikes.Count > 0;
        DateTime? snapshotUtc = captured ? chain.AsOfUtc : null;

        string exchange = ExchangeOf(key, chain);
        bool marketOpen = IsOpen(nowUtc, exchange, exchange == "MCX" ? "COM" : "FO");
        bool commodity = exchange == "MCX";
        var today = IstTime.DateOf(replay ? asOfUtc!.Value : nowUtc);

        // The spot: the index, or for MCX the future the options are written on
        // (the nearest one expiring on or after the options). An index's
        // "future" is its own nearest contract.
        string spotSymbol = commodity
            ? await NearestFutureAsync(key, exchange, captured ? chain.ExpiryDate : today, cancellationToken) ?? string.Empty
            : UnderlyingCatalog.SpotSymbolFor(key);
        string? futureSymbol = commodity ? null : await NearestFutureAsync(key, exchange, today, cancellationToken);
        DateOnly? futureExpiry = null;

        OptionChainQuoteResponse? spot;
        OptionChainQuoteResponse? futureQuote = null;
        OptionChainQuoteResponse? vix = null;
        var overlay = new OptionChainLiveView.OverlayResult(0, chain.Strikes.Sum(s => (s.Call is null ? 0 : 1) + (s.Put is null ? 0 : 1)), null, null);

        if (replay)
        {
            spot = captured ? OptionChainLiveView.SnapshotSpot(spotSymbol, chain.SpotPrice, chain.AsOfUtc, snapshotSource) : null;

            // MCX: the capture's spot is not the future (see the live branch), so
            // a replay reads the future's own one-minute bar at that moment when
            // the feed recorded one: the last bar finished by then, since a bar
            // that ends after the capture holds a price the capture could not see.
            if (commodity && captured && !string.IsNullOrEmpty(spotSymbol))
            {
                var from = chain.AsOfUtc.AddMinutes(-10);
                var finishedBy = chain.AsOfUtc.AddMinutes(-1);
                var bar = await _dbContext.LiveBars.AsNoTracking()
                    .Where(b => b.Symbol == spotSymbol && b.Resolution == "1m" && b.BarStartUtc >= from && b.BarStartUtc <= finishedBy)
                    .OrderByDescending(b => b.BarStartUtc)
                    .Select(b => new { b.BarStartUtc, b.Close, b.SourceKey })
                    .FirstOrDefaultAsync(cancellationToken);
                if (bar is not null && bar.Close > 0)
                {
                    spot = new OptionChainQuoteResponse
                    {
                        Symbol = spotSymbol,
                        LastPrice = bar.Close,
                        AsOfUtc = bar.BarStartUtc.AddMinutes(1),
                        SourceKey = bar.SourceKey,
                        Basis = "bar",
                    };
                }
            }

            if (spot?.LastPrice is > 0 && captured) chain.SpotPrice = spot.LastPrice.Value;
        }
        else
        {
            var headerSymbols = new[] { spotSymbol, futureSymbol, VixSymbol }
                .Where(s => !string.IsNullOrEmpty(s))
                .Select(s => s!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var headerQuotes = await QuotesAsync(headerSymbols, withPacketClose: true, cancellationToken);

            if (captured)
            {
                var legSymbols = chain.Strikes
                    .SelectMany(s => new[] { s.Call?.Symbol, s.Put?.Symbol })
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Select(s => s!)
                    .ToList();
                var legQuotes = await QuotesAsync(legSymbols, withPacketClose: false, cancellationToken);
                overlay = OptionChainLiveView.Overlay(chain, legQuotes, chain.AsOfUtc, nowUtc);
            }

            var spotQuote = OptionChainLiveView.QuoteOf(headerQuotes.GetValueOrDefault(spotSymbol), nowUtc, marketOpen);
            // For MCX the future's own quote, however old, beats the capture's
            // spot: Dhan's chain reports an underlying price for commodities that
            // is not the future the options are written on (14 Sep: 9,577 against
            // a future at 9,971, which put-call parity on the same chain agreed
            // with). An old price of the right contract, labelled with its time,
            // is the lesser evil.
            spot = commodity && spotQuote is not null && (spotQuote.IsLive || snapshotUtc is null || IstTime.DateOf(spotQuote.AsOfUtc!.Value) == IstTime.DateOf(snapshotUtc.Value))
                ? spotQuote
                : OptionChainLiveView.ChooseSpot(spotQuote, spotSymbol, chain.SpotPrice, snapshotUtc, snapshotSource);
            if (futureSymbol is not null)
                futureQuote = OptionChainLiveView.QuoteOf(headerQuotes.GetValueOrDefault(futureSymbol), nowUtc, marketOpen);
            vix = OptionChainLiveView.QuoteOf(headerQuotes.GetValueOrDefault(VixSymbol), nowUtc, IsOpen(nowUtc, "NSE", "CM"));

            // The chain is read against the spot as it is now, not as it was at
            // the last capture: ATM, max pain's neighbourhood and the spot line
            // all move with it.
            if (spot?.LastPrice is > 0 && captured) chain.SpotPrice = spot.LastPrice.Value;
        }

        if (futureSymbol is not null && futureQuote is not null)
        {
            futureExpiry = await _dbContext.Instruments.AsNoTracking()
                .Where(i => i.Symbol == futureSymbol)
                .Select(i => i.ExpiryDate)
                .FirstOrDefaultAsync(cancellationToken);
        }

        if (captured) OptionChainLiveView.Summarise(chain);

        var header = OptionChainLiveView.Header(chain, replay ? chain.AsOfUtc : nowUtc, nowUtc);
        header.Exchange = exchange;
        header.MarketOpen = !replay && marketOpen;
        header.Spot = spot;
        header.SpotIsFuture = commodity;
        header.Future = OptionChainLiveView.FutureOf(futureQuote, futureExpiry, spot?.LastPrice);
        header.Vix = vix;
        header.SnapshotCapturedUtc = snapshotUtc;
        header.SnapshotSourceKey = snapshotSource;
        header.LiveLegs = overlay.LiveLegs;
        header.TotalLegs = overlay.TotalLegs;

        var liveTimes = new List<(DateTime Utc, string? Source)>();
        if (overlay.NewestUtc is { } legUtc) liveTimes.Add((legUtc, overlay.SourceKey));
        if (spot is { IsLive: true, AsOfUtc: { } spotUtc }) liveTimes.Add((spotUtc, spot.SourceKey));
        if (liveTimes.Count > 0)
        {
            var newest = liveTimes.MaxBy(x => x.Utc);
            header.LiveOverlayUtc = newest.Utc;
            header.LiveSourceKey = newest.Source;
        }

        header.Mode = replay ? "replay" : liveTimes.Count > 0 ? "live" : "snapshot";

        if (_lotSizes is not null)
        {
            var lot = await _lotSizes.ResolveForUnderlyingAsync(key, cancellationToken);
            header.LotSize = lot.Source == LotSizeInfo.SourceUnknown ? null : lot.LotSize;
            header.LotSizeSource = lot.Source;
        }

        chain.Header = header;
        return chain;
    }

    /// <summary>
    /// The chain's whole session, one point per capture: spot, total OI each
    /// side and the PCR. At most <paramref name="maxPoints"/>, thinned evenly
    /// with the newest always kept.
    /// </summary>
    public async Task<OptionChainTrendResponse> GetTrendAsync(
        string underlying,
        DateOnly? expiry,
        DateTime? toUtc,
        int maxPoints = 400,
        CancellationToken cancellationToken = default)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();
        var response = new OptionChainTrendResponse { Underlying = key };

        var expiryToRead = expiry ?? await DefaultExpiryAsync(key, toUtc, cancellationToken);
        if (expiryToRead is not { } expiryDate) return response;

        var query = _dbContext.OptionChainSnapshots.AsNoTracking().Where(x => x.Underlying == key && x.ExpiryDate == expiryDate);
        if (toUtc is not null) query = query.Where(x => x.CapturedUtc <= toUtc);

        var newest = await query
            .OrderByDescending(x => x.CapturedUtc)
            .Select(x => (DateTime?)x.CapturedUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (newest is not { } untilUtc) return response;

        var day = IstTime.DateOf(untilUtc);
        var fromUtc = IstTime.StartOfDayUtc(day);

        response.ExpiryDate = expiryDate;
        response.SessionDate = day;

        var points = await _dbContext.OptionChainSnapshots.AsNoTracking()
            .Where(x => x.Underlying == key && x.ExpiryDate == expiryDate
                        && x.CapturedUtc >= fromUtc && x.CapturedUtc <= untilUtc)
            .GroupBy(x => x.CapturedUtc)
            .Select(g => new OptionChainTrendPointResponse
            {
                CapturedUtc = g.Key,
                SpotPrice = g.Max(x => x.SpotPrice),
                CallOpenInterest = g.Sum(x => x.OptionType == "CE" ? (x.OpenInterest ?? 0L) : 0L),
                PutOpenInterest = g.Sum(x => x.OptionType == "PE" ? (x.OpenInterest ?? 0L) : 0L),
                CallOpenInterestChange = g.Sum(x => x.OptionType == "CE" && x.OpenInterest != null && x.OpenInterestAtOpen != null
                    ? x.OpenInterest!.Value - x.OpenInterestAtOpen!.Value : 0L),
                PutOpenInterestChange = g.Sum(x => x.OptionType == "PE" && x.OpenInterest != null && x.OpenInterestAtOpen != null
                    ? x.OpenInterest!.Value - x.OpenInterestAtOpen!.Value : 0L),
            })
            .OrderBy(x => x.CapturedUtc)
            .ToListAsync(cancellationToken);

        response.Captures = points.Count;
        foreach (var point in Thin(points, maxPoints))
        {
            point.PutCallRatio = OptionChainAnalytics.PutCallRatio(point.PutOpenInterest, point.CallOpenInterest);
            response.Points.Add(point);
        }

        return response;
    }

    /// <summary>Every n-th item so at most <paramref name="max"/> remain, always ending on the last.</summary>
    public static IReadOnlyList<T> Thin<T>(IReadOnlyList<T> items, int max)
    {
        if (max <= 1 || items.Count <= max) return items;
        int stride = (int)Math.Ceiling(items.Count / (double)(max - 1));
        var kept = new List<T>(max);
        for (int i = 0; i < items.Count; i += stride) kept.Add(items[i]);
        if (!ReferenceEquals(kept[^1], items[^1])) kept.Add(items[^1]);
        return kept;
    }

    /// <summary>Live quotes by symbol, the raw payload's close parsed only where asked for.</summary>
    private async Task<Dictionary<string, LiveQuoteSample>> QuotesAsync(
        IReadOnlyCollection<string> symbols,
        bool withPacketClose,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, LiveQuoteSample>(StringComparer.Ordinal);
        if (symbols.Count == 0) return result;

        if (withPacketClose)
        {
            var rows = await _dbContext.LiveQuotesLatest.AsNoTracking()
                .Where(x => symbols.Contains(x.Symbol))
                .Select(x => new { x.Symbol, x.LastTradedPrice, x.BidPrice, x.AskPrice, x.Volume, x.OpenInterest, x.Close, x.UpdatedUtc, x.SourceKey, x.RawPayload })
                .ToListAsync(cancellationToken);
            foreach (var r in rows)
            {
                result[r.Symbol] = new LiveQuoteSample(r.Symbol, r.LastTradedPrice, r.BidPrice, r.AskPrice, r.Volume, r.OpenInterest,
                    r.Close, OptionChainLiveView.PacketCloseOf(r.RawPayload), DateTime.SpecifyKind(r.UpdatedUtc, DateTimeKind.Utc), r.SourceKey);
            }
        }
        else
        {
            var rows = await _dbContext.LiveQuotesLatest.AsNoTracking()
                .Where(x => symbols.Contains(x.Symbol))
                .Select(x => new { x.Symbol, x.LastTradedPrice, x.BidPrice, x.AskPrice, x.Volume, x.OpenInterest, x.Close, x.UpdatedUtc, x.SourceKey })
                .ToListAsync(cancellationToken);
            foreach (var r in rows)
            {
                result[r.Symbol] = new LiveQuoteSample(r.Symbol, r.LastTradedPrice, r.BidPrice, r.AskPrice, r.Volume, r.OpenInterest,
                    r.Close, null, DateTime.SpecifyKind(r.UpdatedUtc, DateTimeKind.Utc), r.SourceKey);
            }
        }

        return result;
    }

    /// <summary>Whether an exchange is trading; false when there are no rules for it rather than a thrown request.</summary>
    private bool IsOpen(DateTime nowUtc, string exchange, string segment)
    {
        if (_sessions is null) return false;
        try
        {
            return _sessions.IsMarketOpen(nowUtc, exchange, segment);
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The nearest futures contract of an underlying expiring on or after a day.</summary>
    private Task<string?> NearestFutureAsync(string underlying, string exchange, DateOnly onOrAfter, CancellationToken cancellationToken)
        => _dbContext.Instruments.AsNoTracking()
            .Where(i => i.Underlying == underlying && i.Exchange == exchange && i.InstrumentType == "FUT"
                        && i.ExpiryDate != null && i.ExpiryDate >= onOrAfter)
            .OrderBy(i => i.ExpiryDate)
            .Select(i => (string?)i.Symbol)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>The exchange whose hours gate the chain: from a captured contract when there is one.</summary>
    public static string ExchangeOf(string underlying, OptionChainResponse chain)
    {
        var symbol = chain.Strikes.Select(s => s.Call?.Symbol ?? s.Put?.Symbol).FirstOrDefault(s => !string.IsNullOrEmpty(s));
        if (symbol is not null && symbol.IndexOf(':') is > 0 and var colon) return symbol[..colon].ToUpperInvariant();
        if (UnderlyingCatalog.IsCommodity(underlying)) return "MCX";
        var spot = UnderlyingCatalog.SpotSymbolFor(underlying);
        return spot.IndexOf(':') is > 0 and var c ? spot[..c] : "NSE";
    }

    // ------------------------------------------------------------------
    // Read: one strike's day
    // ------------------------------------------------------------------

    /// <summary>Every snapshot of one strike between two moments, oldest first.</summary>
    public async Task<OptionChainSeriesResponse> GetSeriesAsync(
        string underlying,
        DateOnly? expiry,
        decimal strike,
        DateTime? fromUtc,
        DateTime? toUtc,
        CancellationToken cancellationToken = default)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();

        var query = _dbContext.OptionChainSnapshots.AsNoTracking()
            .Where(x => x.Underlying == key && x.StrikePrice == strike);

        if (expiry is not null) query = query.Where(x => x.ExpiryDate == expiry);
        if (fromUtc is not null) query = query.Where(x => x.CapturedUtc >= fromUtc);
        if (toUtc is not null) query = query.Where(x => x.CapturedUtc <= toUtc);

        var rows = await query.OrderBy(x => x.CapturedUtc).ToListAsync(cancellationToken);

        if (expiry is null && rows.Count > 0)
        {
            // No expiry named: each day's points are that day's nearest expiry,
            // the one recorded every minute, which is what every point was before
            // later expiries were recorded too. Asked of the underlying's whole
            // chain, not of this strike's rows: a far strike may be listed only
            // in a later expiry, and its points would then switch contract.
            var nearestByDay = new Dictionary<DateOnly, DateOnly>();
            foreach (var day in rows.Select(x => IstTime.DateOf(x.CapturedUtc)).Distinct())
            {
                var dayEndUtc = IstTime.EndOfDayUtc(day);
                var untilUtc = toUtc is not null && toUtc < dayEndUtc ? toUtc.Value : dayEndUtc;
                nearestByDay[day] = await NearestRecordedExpiryAsync(key, day, untilUtc, cancellationToken)
                                    ?? rows.Where(x => IstTime.DateOf(x.CapturedUtc) == day).Min(x => x.ExpiryDate);
            }
            rows = rows.Where(x => x.ExpiryDate == nearestByDay[IstTime.DateOf(x.CapturedUtc)]).ToList();
        }

        var response = new OptionChainSeriesResponse
        {
            Underlying = key,
            StrikePrice = strike,
            ExpiryDate = expiry ?? (rows.Count > 0 ? rows[0].ExpiryDate : default),
            OpenInterestUnavailable = rows.Count == 0 || rows.All(x => x.OpenInterest is null or 0),
        };

        foreach (var group in rows.GroupBy(x => x.CapturedUtc).OrderBy(g => g.Key))
        {
            var call = group.FirstOrDefault(x => x.OptionType == "CE");
            var put = group.FirstOrDefault(x => x.OptionType == "PE");

            long? callChange = Change(call);
            long? putChange = Change(put);

            response.Points.Add(new OptionChainSeriesPointResponse
            {
                CapturedUtc = group.Key,
                SpotPrice = group.First().SpotPrice,
                CallLastTradedPrice = call?.LastTradedPrice,
                PutLastTradedPrice = put?.LastTradedPrice,
                CallOpenInterest = call?.OpenInterest,
                PutOpenInterest = put?.OpenInterest,
                CallOpenInterestChange = callChange,
                PutOpenInterestChange = putChange,
                // The blue line on the multi-OI page: how much more (or less)
                // is being written on the put side than the call side.
                OpenInterestChangeDifference = putChange is not null && callChange is not null
                    ? putChange - callChange
                    : null,
                CallVolume = call?.Volume,
                PutVolume = put?.Volume,
            });
        }

        return response;

        static long? Change(OptionChainSnapshot? row)
            => row?.OpenInterest is not null && row.OpenInterestAtOpen is not null
                ? row.OpenInterest - row.OpenInterestAtOpen
                : null;
    }

    /// <summary>
    /// When the chain was last captured, for any underlying.
    /// </summary>
    /// <remarks>
    /// Reported next to the poller's process status because the two are not the
    /// same thing: a poller that started but cannot reach the broker is up,
    /// healthy-looking, and recording nothing.
    /// </remarks>
    public async Task<DateTime?> GetLastCaptureUtcAsync(CancellationToken cancellationToken = default, string? sourceKey = null, string? underlying = null, DateTime? sinceUtc = null)
        => await _dbContext.OptionChainSnapshots
            .AsNoTracking()
            .Where(x => (sinceUtc == null || x.CapturedUtc >= sinceUtc) && (sourceKey == null || x.SourceKey == sourceKey) && (underlying == null || x.Underlying == underlying))
            .OrderByDescending(x => x.CapturedUtc)
            .Select(x => (DateTime?)x.CapturedUtc)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Which expiries have been captured for an underlying.</summary>
    public Task<List<DateOnly>> GetExpiriesAsync(string underlying, CancellationToken cancellationToken = default)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();
        return _dbContext.OptionChainSnapshots.AsNoTracking()
            .Where(x => x.Underlying == key)
            .Select(x => x.ExpiryDate)
            .Distinct()
            .OrderBy(x => x)
            .ToListAsync(cancellationToken);
    }

    // ------------------------------------------------------------------
    // Which expiry
    // ------------------------------------------------------------------

    /// <summary>Candidate expiries a lookup steps through before it gives up; a handful is plenty.</summary>
    private const int MaxExpiryProbes = 8;

    /// <summary>How far past the day an expiry is looked for: beyond the next month's monthly, nothing is recorded.</summary>
    private const int RecordedExpiryDaysAhead = 120;

    /// <summary>
    /// The expiry a read that names none is about: the nearest one recorded on
    /// the IST day of the newest capture at or before <paramref name="asOfUtc"/>
    /// (now when null). Null when nothing is recorded by then.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Until 30 Oct 2026 the recorder captured the nearest expiry only, so "the
    /// newest capture" and "the nearest expiry" were the same rows. Since then
    /// it also captures some underlyings' later expiries every few minutes, and
    /// every reader that names no expiry (ChainFlowBuy, the AI desk, the chain
    /// page before an expiry is picked) would otherwise read next week's chain
    /// whenever it happened to be the newest, and its OI flow would jump between
    /// the two.
    /// </para>
    /// <para>
    /// The nearest is the expiry the recorder follows every minute: the
    /// smallest one not before the day among that day's captures. Later
    /// expiries are only ever captured after it in the same round, so they never
    /// stand in for it. Each step is a probe of the (underlying, expiry, time)
    /// index, cheap however many expiries the table holds.
    /// </para>
    /// </remarks>
    public async Task<DateOnly?> DefaultExpiryAsync(string underlying, DateTime? asOfUtc, CancellationToken cancellationToken = default)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();

        var captures = _dbContext.OptionChainSnapshots.AsNoTracking().Where(x => x.Underlying == key);
        if (asOfUtc is not null) captures = captures.Where(x => x.CapturedUtc <= asOfUtc);
        var newest = await captures
            .OrderByDescending(x => x.CapturedUtc)
            .Select(x => new { x.CapturedUtc, x.ExpiryDate })
            .FirstOrDefaultAsync(cancellationToken);
        if (newest is null) return null;

        // The newest capture's own expiry only when the day's captures name no
        // expiry from that day on: FYERS rows stored before 27 Sep 2026 date
        // some monthlies two days early, before the day they were captured on.
        return await NearestRecordedExpiryAsync(key, IstTime.DateOf(newest.CapturedUtc), newest.CapturedUtc, cancellationToken)
               ?? newest.ExpiryDate;
    }

    /// <summary>
    /// The smallest expiry not before <paramref name="day"/> with a capture on
    /// that IST day at or before <paramref name="untilUtc"/>. Probes of the
    /// (underlying, expiry, time) index only: the data gateway asks it a day at
    /// a time, as finding an underlying's newest capture across every expiry
    /// can read many rows.
    /// </summary>
    public async Task<DateOnly?> NearestRecordedExpiryAsync(string key, DateOnly day, DateTime untilUtc, CancellationToken cancellationToken)
    {
        var dayStartUtc = IstTime.StartOfDayUtc(day);
        var rows = _dbContext.OptionChainSnapshots.AsNoTracking().Where(x => x.Underlying == key);

        var from = day;
        for (int probe = 0; probe < MaxExpiryProbes; probe++)
        {
            var candidate = await rows.Where(x => x.ExpiryDate >= from).MinAsync(x => (DateOnly?)x.ExpiryDate, cancellationToken);
            if (candidate is not { } expiry) return null;

            // An expiry recorded on other days but not this one (a later expiry
            // of last week, a capture made by hand) is stepped over.
            if (await rows.AnyAsync(x => x.ExpiryDate == expiry && x.CapturedUtc >= dayStartUtc && x.CapturedUtc <= untilUtc, cancellationToken))
                return expiry;
            from = expiry.AddDays(1);
        }

        return null;
    }

    /// <summary>
    /// The expiries recorded for an underlying on one IST day, each with how
    /// many captures it has and how far apart they usually are, and which one a
    /// read that names no expiry gets. The day of the newest capture when
    /// <paramref name="day"/> is null.
    /// </summary>
    public async Task<OptionChainRecordedExpiriesResponse> GetRecordedExpiriesAsync(
        string underlying,
        DateOnly? day,
        CancellationToken cancellationToken = default)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();
        var response = new OptionChainRecordedExpiriesResponse { Underlying = key };
        var rows = _dbContext.OptionChainSnapshots.AsNoTracking().Where(x => x.Underlying == key);

        if (day is not { } session)
        {
            var newest = await rows
                .OrderByDescending(x => x.CapturedUtc)
                .Select(x => (DateTime?)x.CapturedUtc)
                .FirstOrDefaultAsync(cancellationToken);
            if (newest is null) return response;
            session = IstTime.DateOf(newest.Value);
        }

        response.SessionDate = session;
        var fromUtc = IstTime.StartOfDayUtc(session);
        var untilUtc = IstTime.StartOfDayUtc(session.AddDays(1));

        // One expiry at a time, each an index probe, rather than a DISTINCT over
        // the underlying's rows, which would read every one of them.
        var from = session;
        var last = session.AddDays(RecordedExpiryDaysAhead);
        while (true)
        {
            var candidate = await rows.Where(x => x.ExpiryDate >= from && x.ExpiryDate <= last)
                .MinAsync(x => (DateOnly?)x.ExpiryDate, cancellationToken);
            if (candidate is not { } expiry) break;
            from = expiry.AddDays(1);

            var stamps = await rows
                .Where(x => x.ExpiryDate == expiry && x.CapturedUtc >= fromUtc && x.CapturedUtc < untilUtc)
                .Select(x => x.CapturedUtc)
                .Distinct()
                .OrderBy(x => x)
                .ToListAsync(cancellationToken);
            if (stamps.Count == 0) continue;

            response.Expiries.Add(new OptionChainRecordedExpiryResponse
            {
                ExpiryDate = expiry,
                Captures = stamps.Count,
                FirstCapturedUtc = DateTime.SpecifyKind(stamps[0], DateTimeKind.Utc),
                LastCapturedUtc = DateTime.SpecifyKind(stamps[^1], DateTimeKind.Utc),
                TypicalIntervalSeconds = TypicalIntervalSeconds(stamps),
            });
        }

        response.DefaultExpiry = await NearestRecordedExpiryAsync(key, session, IstTime.EndOfDayUtc(session), cancellationToken)
                                 ?? response.Expiries.FirstOrDefault()?.ExpiryDate;
        foreach (var recorded in response.Expiries) recorded.IsDefault = recorded.ExpiryDate == response.DefaultExpiry;
        return response;
    }

    /// <summary>
    /// The median gap between consecutive captures, in whole seconds; null with
    /// fewer than two. The median, so an outage of an hour does not make a
    /// minute's cadence read as ten.
    /// </summary>
    public static int? TypicalIntervalSeconds(IReadOnlyList<DateTime> sortedStamps)
    {
        if (sortedStamps.Count < 2) return null;
        var gaps = new List<double>(sortedStamps.Count - 1);
        for (int i = 1; i < sortedStamps.Count; i++) gaps.Add((sortedStamps[i] - sortedStamps[i - 1]).TotalSeconds);
        gaps.Sort();
        double median = gaps.Count % 2 == 1 ? gaps[gaps.Count / 2] : (gaps[gaps.Count / 2 - 1] + gaps[gaps.Count / 2]) / 2;
        return (int)Math.Round(median, MidpointRounding.AwayFromZero);
    }

    // ------------------------------------------------------------------
    // Which days
    // ------------------------------------------------------------------

    /// <summary>
    /// How long the list of recorded days is answered from memory before its
    /// newest end is read again. A session's first capture can take this long
    /// to be listed; the chain page offers the session it shows live whatever
    /// the list says.
    /// </summary>
    public static readonly TimeSpan RecordedDaysFor = TimeSpan.FromMinutes(2);

    /// <summary>A list nobody has asked for in this long is let go.</summary>
    private static readonly TimeSpan RecordedDaysIdle = TimeSpan.FromHours(12);

    /// <summary>
    /// How far before the newest listed day a refresh looks for expiries that
    /// may still be captured. FYERS rows stored before 27 Sep 2026 date some
    /// monthlies two days early, so an expiry can be captured past its date.
    /// </summary>
    private const int RecordedDaysExpiryLag = 7;

    /// <summary>The recorded days, newest first, and when the newest end was last read.</summary>
    private sealed record RecordedDays(IReadOnlyList<DateOnly> Days, DateTime CheckedUtc);

    /// <summary>
    /// Every IST day the underlying's chain was recorded on, newest first: the
    /// days the chain page can be rewound to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The table is some 15 GB and no index holds the day of a capture, so a
    /// DISTINCT over the day would read every one of the underlying's rows.
    /// This walks (Underlying, ExpiryDate, CapturedUtc) instead, a loose index
    /// scan done from here: the next expiry after the last one found, then
    /// within that expiry the first capture from the next IST midnight not
    /// already listed. Every read is one descent of that index with LIMIT 1,
    /// index-only since the three columns are the index, so a list costs about
    /// one read per recorded day and two or three per expiry, however many
    /// rows a day holds: a few hundred reads for a year of weekly expiries.
    /// No new index is needed; building one on the live table would hold up
    /// the recorder's writes while it built.
    /// </para>
    /// <para>
    /// A day that has ended cannot gain captures, so once listed only the
    /// newest end is read again, every <see cref="RecordedDaysFor"/>: the
    /// expiries that can still be captured, from the newest listed day on,
    /// which is a dozen reads. A day of chains imported after the list was
    /// built is listed once the list has gone unasked for half a day, or
    /// after a restart.
    /// </para>
    /// </remarks>
    public async Task<OptionChainRecordedDaysResponse> GetRecordedDaysAsync(string underlying, CancellationToken cancellationToken = default)
    {
        string key = (underlying ?? string.Empty).Trim().ToUpperInvariant();
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var cacheKey = ("chain-recorded-days", key);

        RecordedDays? kept = null;
        _cache?.TryGetValue(cacheKey, out kept);
        if (kept is null || nowUtc - kept.CheckedUtc >= RecordedDaysFor)
        {
            var days = new HashSet<DateOnly>(kept?.Days ?? []);
            DateOnly? newest = kept is { Days.Count: > 0 } ? kept.Days[0] : null;
            await AddRecordedDaysAsync(key, newest, days, cancellationToken);
            kept = new RecordedDays(days.OrderByDescending(d => d).ToList(), nowUtc);
            _cache?.Set(cacheKey, kept, new MemoryCacheEntryOptions { SlidingExpiration = RecordedDaysIdle });
        }

        return new OptionChainRecordedDaysResponse { Underlying = key, Days = kept.Days.ToList() };
    }

    /// <summary>
    /// Adds to <paramref name="days"/> every IST day from <paramref name="fromDay"/>
    /// on (every day, when null) with a capture of the underlying, and says how
    /// many reads of the index that took.
    /// </summary>
    internal async Task<int> AddRecordedDaysAsync(string key, DateOnly? fromDay, ISet<DateOnly> days, CancellationToken cancellationToken)
    {
        var rows = _dbContext.OptionChainSnapshots.AsNoTracking().Where(x => x.Underlying == key);
        DateTime? floorUtc = fromDay is { } first ? IstTime.StartOfDayUtc(first) : null;
        DateOnly? previous = fromDay?.AddDays(-RecordedDaysExpiryLag - 1);
        int reads = 0;

        while (true)
        {
            var later = previous is { } after ? rows.Where(x => x.ExpiryDate > after) : rows;
            reads++;
            var next = await later.OrderBy(x => x.ExpiryDate)
                .Select(x => (DateOnly?)x.ExpiryDate)
                .FirstOrDefaultAsync(cancellationToken);
            if (next is not { } expiry) return reads;
            previous = expiry;

            // The expiry's days, a read each: its first capture from the next
            // midnight not yet listed. A day an earlier expiry listed (a later
            // expiry is captured on the nearest one's days) costs no read.
            var contract = rows.Where(x => x.ExpiryDate == expiry);
            var cursor = floorUtc;
            while (true)
            {
                var from = cursor is { } c ? contract.Where(x => x.CapturedUtc >= c) : contract;
                reads++;
                var at = await from.OrderBy(x => x.CapturedUtc)
                    .Select(x => (DateTime?)x.CapturedUtc)
                    .FirstOrDefaultAsync(cancellationToken);
                if (at is null) break;

                var day = IstTime.DateOf(at.Value);
                days.Add(day);
                var unlisted = day.AddDays(1);
                while (days.Contains(unlisted)) unlisted = unlisted.AddDays(1);
                cursor = IstTime.StartOfDayUtc(unlisted);
            }
        }
    }

    /// <summary>Snapshots are stamped to the second; a chain is not a tick.</summary>
    private static DateTime Truncate(DateTime value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
}
