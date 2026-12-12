using System.Diagnostics;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;

namespace AlgoTrading.Api.Services;

/// <summary>
/// Keeps candle_coverage, the inventory behind <c>GET api/MarketData/coverage</c>:
/// every minute it recounts the (symbol, resolution) pairs whose candles are new, and
/// once a night, and the first time, it counts every pair again a batch at a time
/// (<see cref="CandleCoveragePlan"/>).
/// </summary>
/// <remarks>
/// <para>
/// The minute's look reads the new Ids off the primary key and each changed pair off
/// its slice of the unique index, so it runs at any hour; on a minute with nothing new
/// it is one probe of the primary key. The full count reads the whole unique index, so
/// it runs only at quiet hours (01:00–08:30 IST on a weekday, any time at the weekend)
/// unless the table is small, and for at most <see cref="CandleCoveragePlan.PassSlice"/>
/// a minute. Its place is saved after each batch, so a restart goes on from there.
/// </para>
/// <para>
/// Nothing here takes a lock a writer waits for: the reads are plain SELECTs, and the
/// only rows written are candle_coverage's own and the counter's place in
/// system_settings.
/// </para>
/// <para>
/// A failing minute is an error in the log the first time, then a warning at most once
/// an hour, so Sentinel sees one incident rather than one a minute.
/// </para>
/// </remarks>
public sealed class CandleCoverageService(IServiceScopeFactory scopeFactory, ILogger<CandleCoverageService> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LogFailingEvery = TimeSpan.FromHours(1);

    private DateTime? _failingSinceUtc;
    private DateTime _lastFailureLoggedUtc = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "CandleCoverageService is starting (new candles recounted every minute; every pair recounted from {RecountAt} IST at quiet hours, {QuietFrom}-{QuietUntil} IST on weekdays or any time at the weekend).",
            CandleCoveragePlan.RecountAtIst, CandleCoveragePlan.QuietFromIst, CandleCoveragePlan.QuietUntilIst);

        // Let the API finish booting (migrations, reconcilers) before the first look.
        try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var nowUtc = DateTime.UtcNow;
            try
            {
                await TickAsync(nowUtc, stoppingToken);
                if (_failingSinceUtc is { } since)
                {
                    logger.LogInformation("Candle coverage: counting again after failing since {Since:u}.", since);
                    _failingSinceUtc = null;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _failingSinceUtc ??= nowUtc;
                if (nowUtc - _lastFailureLoggedUtc >= LogFailingEvery)
                {
                    _lastFailureLoggedUtc = nowUtc;
                    if (_failingSinceUtc == nowUtc)
                        logger.LogError(ex, "Candle coverage: the count failed; GET api/MarketData/coverage serves the last counted figures. It is tried again every minute.");
                    else
                        logger.LogWarning(ex, "Candle coverage: still failing since {Since:u}; GET api/MarketData/coverage serves the last counted figures.", _failingSinceUtc);
                }
                else
                {
                    logger.LogInformation("Candle coverage: still failing ({Message}).", ex.Message);
                }
            }

            try { await Task.Delay(Every, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One minute at <paramref name="nowUtc"/>: the look at new candles, then a slice of the full count when one is due. Internal for the tests (unit and PostgreSQL).</summary>
    internal async Task TickAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = new CandleCoverageStore(scope.ServiceProvider.GetRequiredService<TradingDbContext>());
        var state = await store.LoadStateAsync(cancellationToken);
        var clock = Stopwatch.StartNew();
        DateTime Now() => nowUtc + clock.Elapsed;

        long maxId = await store.MaxIdAsync(cancellationToken);
        if (CandleCoveragePlan.NextRange(state, maxId) is { } range)
        {
            int pairs = 0;
            if (!range.IsEmpty)
            {
                foreach (var pair in await store.ChangedPairsAsync(range.AfterId, range.ThroughId, cancellationToken))
                {
                    await store.RecountAsync(pair, Now(), cancellationToken);
                    pairs++;
                }
            }

            // A minute with nothing new leaves the place as it was and writes nothing.
            if (state.RescanFromId != range.NextRescanFromId || state.ScannedThroughId != range.NextScannedThroughId)
            {
                state.RescanFromId = range.NextRescanFromId;
                state.ScannedThroughId = range.NextScannedThroughId;
                state.LastReadUtc = Now();
                await store.SaveStateAsync(state, cancellationToken);
            }

            if (pairs > 0)
            {
                logger.LogDebug("Candle coverage: Ids {After}–{Through} touched {Pairs} pair(s), recounted in {Ms} ms.",
                    range.AfterId + 1, range.ThroughId, pairs, clock.ElapsedMilliseconds);
            }
        }

        if (!CandleCoveragePlan.PassDue(state, nowUtc)) return;
        bool small = await store.IsSmallAsync(cancellationToken);
        if (!CandleCoveragePlan.MayCountAll(nowUtc, small)) return;

        if (state.PassStartedUtc is null)
        {
            state.PassStartedUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
            state.PassAfterSymbol = state.PassAfterResolution = null;
            state.PassPairs = state.PassCandles = 0;
            // The first count also sets where the minute's look starts: candles after
            // this Id are read by the looks, the ones up to it by this count.
            if (state.ScannedThroughId is null) state.ScannedThroughId = state.RescanFromId = maxId;
            await store.SaveStateAsync(state, cancellationToken);
            logger.LogInformation("Candle coverage: counting every (symbol, resolution) of the candles again{First}.",
                state.LastPassCompletedUtc is null ? ", for the first time" : string.Empty);
        }

        var sliceEnds = clock.Elapsed + CandleCoveragePlan.PassSlice;
        while (true)
        {
            CandlePair? after = state.PassAfterSymbol is { } s && state.PassAfterResolution is { } r ? new CandlePair(s, r) : null;
            var batch = await store.PairsAfterAsync(after, CandleCoveragePlan.PairsPerBatch, cancellationToken);
            if (batch.Count == 0)
            {
                var started = state.PassStartedUtc.Value;
                int removed = await store.RemoveUncountedAsync(started, cancellationToken);
                state.LastPassStartedUtc = started;
                state.LastPassCompletedUtc = Now();
                state.LastPassPairs = state.PassPairs;
                state.LastPassCandles = state.PassCandles;
                state.PassStartedUtc = null;
                state.PassAfterSymbol = state.PassAfterResolution = null;
                state.PassPairs = state.PassCandles = 0;
                await store.SaveStateAsync(state, cancellationToken);
                logger.LogInformation(
                    "Candle coverage: counted {Pairs} (symbol, resolution) pairs, {Candles} candles, in {Minutes:F1} min since {Started:u}; {Removed} pair(s) no longer stored removed.",
                    state.LastPassPairs, state.LastPassCandles, (state.LastPassCompletedUtc.Value - started).TotalMinutes, started, removed);
                return;
            }

            foreach (var pair in batch)
            {
                state.PassCandles += await store.RecountAsync(pair, Now(), cancellationToken);
                state.PassPairs++;
            }

            state.PassAfterSymbol = batch[^1].Symbol;
            state.PassAfterResolution = batch[^1].Resolution;
            await store.SaveStateAsync(state, cancellationToken);

            if (clock.Elapsed >= sliceEnds || !CandleCoveragePlan.MayCountAll(Now(), small)) return;
        }
    }
}
