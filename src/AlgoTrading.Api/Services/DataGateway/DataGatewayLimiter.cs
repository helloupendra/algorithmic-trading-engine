using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// The gateway's rate limits, per data token and for every token together: in flight at once, and calls a minute.
/// A singleton, so the counts are the process's.
/// </summary>
/// <remarks>
/// Not ASP.NET's rate-limiting middleware: it runs before authentication in this API (the sign-in limit is per
/// address), so it cannot partition by token. This is asked after the token is known, by
/// <see cref="DataGatewayCallFilter"/>, so only real tokens get a partition and a stranger cannot make the limiter grow.
/// Nothing queues: a call over a limit is answered 429 at once with Retry-After.
/// </remarks>
public sealed class DataGatewayLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<long> _limiter;

    public DataGatewayLimiter(IOptions<DataGatewayOptions> options)
    {
        var o = options.Value;

        var perTokenInFlight = PartitionedRateLimiter.Create<long, long>(token => RateLimitPartition.GetConcurrencyLimiter(token,
            _ => new ConcurrencyLimiterOptions { PermitLimit = Math.Max(1, o.ConcurrentPerToken), QueueLimit = 0 }));
        var allInFlight = PartitionedRateLimiter.Create<long, int>(_ => RateLimitPartition.GetConcurrencyLimiter(0,
            _ => new ConcurrencyLimiterOptions { PermitLimit = Math.Max(1, o.ConcurrentTotal), QueueLimit = 0 }));
        var perTokenMinute = PartitionedRateLimiter.Create<long, long>(token => RateLimitPartition.GetSlidingWindowLimiter(token,
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, o.RequestsPerMinute),
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0,
            }));

        // The concurrency limits first: a call refused for being one too many at once does not spend a permit of the
        // minute, and one refused by the minute gives its in-flight places back at once.
        _limiter = PartitionedRateLimiter.CreateChained(perTokenInFlight, allInFlight, perTokenMinute);
    }

    /// <summary>A permit for one call of <paramref name="tokenId"/>, or a refused lease; dispose it when the call ends.</summary>
    public RateLimitLease Acquire(long tokenId) => _limiter.AttemptAcquire(tokenId);

    /// <summary>Seconds a refused caller should wait: the limiter's own figure when it has one, else a second.</summary>
    public static int RetryAfterSeconds(RateLimitLease lease) =>
        lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : 1;

    public void Dispose() => _limiter.Dispose();
}
