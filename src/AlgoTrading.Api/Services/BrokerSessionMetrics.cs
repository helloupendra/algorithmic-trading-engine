using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Providers;
using AlgoTrading.Domain.Entities;
using Prometheus;

namespace AlgoTrading.Api.Services;

/// <summary>
/// Whether each daily sign-in broker (Dhan, FYERS) is signed in, on /metrics, so the Grafana board shows it next
/// to the feed that needs it.
/// </summary>
/// <remarks>
/// Read when Prometheus scrapes, with the same test /api/Providers uses for isConnected
/// (<see cref="BrokerSession.IsAuthenticatedAt"/>): an active platform session whose token has neither ended nor
/// been refused. The tokens are stored encrypted and their end is each broker's rule rather than a column, so a
/// read-only SQL role could not answer this honestly; the API can. One small read per broker, at most every
/// <see cref="MinInterval"/>.
/// <para>
/// A read that fails takes both gauges off the page rather than leaving the last answer up: "not known" must
/// not look like "signed in". It never fails the scrape, whose other metrics matter more.
/// </para>
/// </remarks>
public sealed class BrokerSessionMetrics
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(10);

    private static readonly string[] Labels = ["provider"];

    public static readonly Gauge SignedIn = Metrics.CreateGauge(
        "algotrading_broker_signed_in",
        "1 while the platform's session with a daily sign-in broker is valid (isConnected on /api/Providers), else 0",
        new GaugeConfiguration { LabelNames = Labels });

    public static readonly Gauge ExpiresAt = Metrics.CreateGauge(
        "algotrading_broker_session_expires_timestamp_seconds",
        "When the broker session's token ends by the broker's rule (Unix seconds); absent when there is no session",
        new GaugeConfiguration { LabelNames = Labels });

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<BrokerSessionMetrics> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _published = new(StringComparer.Ordinal);
    private DateTimeOffset _lastRead = DateTimeOffset.MinValue;

    public BrokerSessionMetrics(IServiceScopeFactory scopes, ILogger<BrokerSessionMetrics> logger, TimeProvider? time = null)
    {
        _scopes = scopes;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Reads the sessions before every collection of the default registry.</summary>
    public static void Register(IServiceProvider services)
    {
        var metrics = new BrokerSessionMetrics(
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<ILogger<BrokerSessionMetrics>>());
        Metrics.DefaultRegistry.AddBeforeCollectCallback(metrics.RefreshAsync);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        // A read already under way answers this scrape too.
        if (!await _gate.WaitAsync(0, cancellationToken)) return;
        try
        {
            var now = _time.GetUtcNow();
            if (now - _lastRead < MinInterval) return;
            _lastRead = now;

            using var scope = _scopes.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<IProviderCatalog>();
            var sessions = scope.ServiceProvider.GetRequiredService<IBrokerSessionStore>();

            foreach (var descriptor in catalog.Descriptors)
            {
                if (descriptor.Auth != ProviderAuthKind.OAuthDaily) continue;
                var session = await sessions.GetForProviderAsync(descriptor.Key, cancellationToken);
                Publish(descriptor.Key, session, now.UtcDateTime);
                _published.Add(descriptor.Key);
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            foreach (var provider in _published)
            {
                SignedIn.WithLabels(provider).Unpublish();
                ExpiresAt.WithLabels(provider).Unpublish();
            }
            _logger.LogWarning("Could not read the broker sessions for /metrics ({Type}: {Message}); their gauges are off the page until a read works.",
                ex.GetType().Name, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sets one broker's gauges from its active platform session, or from its absence.</summary>
    internal static void Publish(string provider, BrokerSession? session, DateTime nowUtc)
    {
        SignedIn.WithLabels(provider).Set(session is not null && session.IsAuthenticatedAt(nowUtc) ? 1 : 0);

        if (session?.ExpiresAtUtc is { } ends)
        {
            ExpiresAt.WithLabels(provider).Set(new DateTimeOffset(DateTime.SpecifyKind(ends, DateTimeKind.Utc)).ToUnixTimeSeconds());
        }
        else
        {
            ExpiresAt.WithLabels(provider).Unpublish();
        }
    }
}
