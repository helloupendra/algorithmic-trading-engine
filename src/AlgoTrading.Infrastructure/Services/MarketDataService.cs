using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Providers;
using AlgoTrading.Contracts.MarketData;
using System.Runtime.ExceptionServices;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services.OptionHistory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Services;

/// <summary>
/// The order a history sync asks its vendors in: the keys named in
/// <c>MarketData:HistoryFirst</c> first, in that order ("dhan" when the setting
/// is absent), then the rest in the router's own order. Pure, so it is pinned by tests.
/// </summary>
/// <remarks>
/// Not the router's order for every capability: that one ranks FYERS first, and
/// moving Dhan ahead there would also move option backfills and the Data
/// Sources page. Here it reaches only <see cref="MarketDataService.SyncHistoryAsync"/>:
/// the live warm-up, the backtest feed and the nightly candle archive. From
/// 2 Dec 2026 Dhan is the paid data plan and signs itself in at 08:00, while
/// FYERS needs a person every morning; until then a morning without the FYERS
/// sign-in had no history at all (Ghost V2 started blind on 2 Dec).
/// </remarks>
public static class HistoryVendorOrder
{
    public const string SettingKey = "MarketData:HistoryFirst";

    public static readonly IReadOnlyList<string> Default = ["dhan"];

    /// <summary>The configured keys; <see cref="Default"/> when the setting is absent, none when it is empty.</summary>
    public static IReadOnlyList<string> First(IConfiguration? configuration) =>
        configuration?[SettingKey] is { } text
            ? text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : Default;

    /// <summary>
    /// The vendors to ask, in order. A connector that serves the platform's own
    /// store holds nothing the store lacks, so it is left out while any real
    /// vendor is there (as <c>VixBackfill</c> does).
    /// </summary>
    public static IReadOnlyList<IMarketDataProvider> Arrange(IReadOnlyList<IMarketDataProvider> chain, IReadOnlyList<string> first)
    {
        var vendors = chain.Where(p => !p.Descriptor.Capabilities.ServesFromPlatformStore).ToList();
        if (vendors.Count == 0) vendors = chain.ToList();

        // OrderBy is stable: vendors not named keep the router's order behind the named ones.
        return vendors.OrderBy(p => Rank(p.Descriptor.Key)).ToList();

        int Rank(string key)
        {
            for (int i = 0; i < first.Count; i++)
            {
                if (string.Equals(first[i], key, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return first.Count;
        }
    }
}

/// <summary>
/// History sync and stored-history reads, with no idea which vendor is behind
/// them: it asks <see cref="IProviderRouter"/> who serves history, hands the bars
/// to <see cref="IHistoricalCandleStore"/>, and stamps every row with the source.
/// </summary>
public class MarketDataService : IMarketDataService
{
    private readonly IProviderRouter _router;
    private readonly IHistoricalCandleStore _candleStore;
    private readonly TradingDbContext _dbContext;
    private readonly ILogger<MarketDataService> _logger;
    private readonly IndexOptionHistory? _optionHistory;
    private readonly IReadOnlyList<string> _historyFirst;

    public MarketDataService(
        IProviderRouter router,
        IHistoricalCandleStore candleStore,
        TradingDbContext dbContext,
        ILogger<MarketDataService> logger,
        IndexOptionHistory? optionHistory = null,
        IConfiguration? configuration = null)
    {
        _router = router;
        _candleStore = candleStore;
        _dbContext = dbContext;
        _logger = logger;
        _optionHistory = optionHistory;
        _historyFirst = HistoryVendorOrder.First(configuration);
    }

    public async Task<IReadOnlyList<CandleResponse>> SyncHistoryAsync(
        SyncHistoryRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.Symbol))
        {
            throw new ArgumentException("Symbol is required.", nameof(request));
        }

        string resolution = ResolutionCodes.ToCandle(request.Resolution);

        // The request speaks in dates; providers speak in instants. The to-date is
        // taken as the whole day so a same-day sync still gets that session — the
        // inclusive behaviour every caller already relies on.
        DateTime fromUtc = IstTime.StartOfDayUtc(request.FromDate);
        DateTime toUtc = IstTime.EndOfDayUtc(request.ToDate);

        var chain = await _router.ResolveDataChainAsync(ProviderCapability.History, cancellationToken: cancellationToken);
        var vendors = HistoryVendorOrder.Arrange(chain, _historyFirst);

        if (vendors.Count == 0)
        {
            throw new InvalidOperationException(
                "No data provider is bound to 'History'. Bind one on the Data Sources page.");
        }

        // Each vendor in turn until one has bars. A refusal (not signed in, a
        // symbol it does not know) or an empty answer passes to the next; with
        // one vendor its refusal reaches the caller unchanged, as before.
        IMarketDataProvider provider = vendors[0];
        IReadOnlyList<ProviderHistoryBar> bars = [];
        bool answered = false;
        var refusals = new Dictionary<IMarketDataProvider, ExceptionDispatchInfo>();

        foreach (var vendor in vendors)
        {
            try
            {
                var got = await vendor.GetHistoryAsync(request.Symbol, resolution, fromUtc, toUtc, cancellationToken);
                if (!answered || got.Count > 0)
                {
                    provider = vendor;
                    bars = got;
                    answered = true;
                }
                if (got.Count > 0) break;

                _logger.LogInformation(
                    "History sync for {Symbol} ({Resolution}): {Vendor} had no bars from {From:u} to {To:u}; asking the next vendor.",
                    request.Symbol, resolution, vendor.Descriptor.Key, fromUtc, toUtc);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (vendors.Count > 1)
            {
                refusals[vendor] = ExceptionDispatchInfo.Capture(ex);
                _logger.LogInformation(
                    "History sync for {Symbol} ({Resolution}): {Vendor} could not serve it ({Message}); asking the next vendor.",
                    request.Symbol, resolution, vendor.Descriptor.Key, ex.Message);
            }
        }

        if (!answered)
        {
            // Every vendor refused. The refusal thrown is the one the router's own
            // first choice gave, so a caller sees what it saw before Dhan went
            // first: FYERS's "Invalid symbol" for an expired contract (the backtest
            // feed reads that as "no history"), its "No valid FYERS session" (the
            // backfill's 409 that says where to sign in).
            refusals[chain.First(c => vendors.Contains(c))].Throw();
        }

        if (provider.Descriptor.Capabilities.ServesFromPlatformStore)
        {
            // These bars came out of the very table an upsert would write them
            // into. Persisting them would re-stamp genuine rows with this
            // connector's key and destroy the lineage they exist to record.
            _logger.LogInformation(
                "History sync for {Symbol} ({Resolution}) read {Fetched} bars from {Source}; not persisted — that connector serves the platform's own store.",
                request.Symbol,
                resolution,
                bars.Count,
                provider.Descriptor.Key);
        }
        else
        {
            var upsert = await _candleStore.UpsertAsync(
                request.Symbol,
                resolution,
                bars,
                provider.Descriptor.Key,
                cancellationToken);

            _logger.LogInformation(
                "History sync for {Symbol} ({Resolution}) from {Source} -> fetched {Fetched}, inserted {Inserted}, updated {Updated}, skipped {Skipped}.",
                request.Symbol,
                resolution,
                provider.Descriptor.Key,
                bars.Count,
                upsert.Inserted,
                upsert.Updated,
                upsert.Skipped);
        }

        return bars
            .Select(x => new CandleResponse
            {
                Symbol = request.Symbol,
                Resolution = resolution,
                TimestampUtc = x.TimestampUtc,
                Open = x.Open,
                High = x.High,
                Low = x.Low,
                Close = x.Close,
                Volume = (long)x.Volume,
            })
            .ToList();
    }

    public async Task<IReadOnlyList<CandleResponse>> GetStoredHistoryAsync(
        GetStoredCandlesRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.Symbol))
        {
            throw new ArgumentException("Symbol is required.", nameof(request.Symbol));
        }

        string resolution = ResolutionCodes.ToCandle(request.Resolution);

        var query = _dbContext.Candles
            .AsNoTracking()
            .Where(x => x.Symbol == request.Symbol && x.Resolution == resolution);

        if (request.FromDate.HasValue)
        {
            DateTime fromUtc = IstTime.StartOfDayUtc(request.FromDate.Value);
            query = query.Where(x => x.TimeStampUtc >= fromUtc);
        }

        if (request.ToDate.HasValue)
        {
            DateTime toUtcExclusive = IstTime.StartOfDayUtc(request.ToDate.Value.AddDays(1));

            query = query.Where(x => x.TimeStampUtc < toUtcExclusive);
        }

        var stored = await query
            .OrderBy(x => x.TimeStampUtc)
            .Select(x => new CandleResponse
            {
                Symbol = x.Symbol,
                Resolution = x.Resolution,
                TimestampUtc = x.TimeStampUtc,
                Open = x.Open,
                High = x.High,
                Low = x.Low,
                Close = x.Close,
                Volume = x.Volume,
            })
            .ToListAsync(cancellationToken);

        if (_optionHistory is null) return stored;

        // An expired index option: the broker has no history for it any more, but the
        // stored Dhan history does. Broker candles win where both have a bar.
        var history = await _optionHistory.CandlesAsync(
            request.Symbol, resolution, request.FromDate, request.ToDate, cancellationToken);
        return MergeCandles(stored, history);
    }

    /// <summary>Both series by bar start; a stored candle wins over a history bar at the same start.</summary>
    public static IReadOnlyList<CandleResponse> MergeCandles(
        IReadOnlyList<CandleResponse> stored,
        IReadOnlyList<CandleResponse> history)
    {
        if (history.Count == 0) return stored;
        if (stored.Count == 0) return history;
        var starts = stored.Select(x => x.TimestampUtc).ToHashSet();
        return stored.Concat(history.Where(x => !starts.Contains(x.TimestampUtc)))
            .OrderBy(x => x.TimestampUtc)
            .ToList();
    }
}
