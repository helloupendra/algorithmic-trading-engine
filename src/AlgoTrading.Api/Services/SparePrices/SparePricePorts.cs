using System.Globalization;
using System.Text.Json;
using AlgoTrading.Api.Hubs;
using AlgoTrading.Application.UseCases.LiveData;
using AlgoTrading.Contracts.LiveData;
using AlgoTrading.Infrastructure.Providers.Upstox;
using StackExchange.Redis;

namespace AlgoTrading.Api.Services.SparePrices;

/// <summary>Where the backup price is read.</summary>
public interface ISparePriceSource
{
    /// <summary>The source's key for a desk option symbol; null when it lists no such contract.</summary>
    Task<string?> ContractKeyAsync(string symbol, CancellationToken cancellationToken);

    /// <summary>The prices now, by key; a key without a price is left out.</summary>
    Task<IReadOnlyDictionary<string, UpstoxQuote>> QuotesAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);
}

/// <summary>Where the backup price goes: everywhere a feed's tick goes.</summary>
public interface ISparePriceSink
{
    Task PublishAsync(IReadOnlyList<UpsertLiveTickRequest> ticks, DateTime nowUtc, CancellationToken cancellationToken);
}

/// <summary>Upstox, with the day's sign-in.</summary>
public sealed class UpstoxSparePriceSource(IServiceScopeFactory scopes, UpstoxInstruments instruments) : ISparePriceSource
{
    public async Task<string?> ContractKeyAsync(string symbol, CancellationToken cancellationToken) =>
        (await instruments.ResolveAsync(symbol, cancellationToken))?.InstrumentKey;

    public async Task<IReadOnlyDictionary<string, UpstoxQuote>> QuotesAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UpstoxApiClient>().QuotesAsync(keys, cancellationToken);
    }
}

/// <summary>
/// The console's push, the tables, then the stream the scripts read. The tables come before the
/// stream: a script's exit decided on the tick is priced from the stored quote.
/// </summary>
public sealed class DeskSparePriceSink(IServiceScopeFactory scopes, LiveTickDispatcher console, IConnectionMultiplexer redis) : ISparePriceSink
{
    public async Task PublishAsync(IReadOnlyList<UpsertLiveTickRequest> ticks, DateTime nowUtc, CancellationToken cancellationToken)
    {
        console.Enqueue(ticks);

        await using (var scope = scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<UpsertLiveTicksUseCase>().ExecuteAsync(ticks, cancellationToken);
        }

        // No length limit here: the feed trims the stream (REDIS_STREAM_MAXLEN) on its own writes.
        var stream = redis.GetDatabase();
        foreach (var tick in ticks) await stream.StreamAddAsync(RedisFeedTickSource.Stream, StreamEntry(tick, nowUtc));
    }

    /// <summary>
    /// The entry the feed would write (messaging/redis_publisher.py), marked <c>isSpare</c>. Whatever judges the feed by
    /// this stream must pass such an entry over (RedisFeedTickSource, Sentinel, the pager), and a script opens nothing
    /// on one (strategies/tick_gate.py).
    /// </summary>
    public static NameValueEntry[] StreamEntry(UpsertLiveTickRequest tick, DateTime nowUtc)
    {
        int colon = tick.Symbol.IndexOf(':');
        string exchange = colon > 0 ? tick.Symbol[..colon] : string.Empty;
        string payload = JsonSerializer.Serialize(new
        {
            exchange,
            symbol = tick.Symbol,
            dataType = tick.DataType,
            exchangeTimestampUtc = (string?)null,
            lastTradedPrice = tick.LastTradedPrice,
            bidPrice = tick.BidPrice,
            askPrice = tick.AskPrice,
            bidSize = tick.BidSize,
            askSize = tick.AskSize,
            open = tick.Open,
            high = tick.High,
            low = tick.Low,
            close = tick.PrevClose,
            volume = tick.Volume,
            openInterest = tick.OpenInterest,
            receivedUtc = nowUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture),
            rawPayload = string.Empty,
            sourceKey = tick.SourceKey,
            isReplay = false,
            isSpare = true,
        });
        return [new("payload", payload), new("symbol", tick.Symbol), new("exchange", exchange), new("dataType", tick.DataType)];
    }
}
