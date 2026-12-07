using System.Text;
using AlgoTrading.Api.Services;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Providers;
using AlgoTrading.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Prometheus;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The Grafana board shows whether Dhan and FYERS are signed in from /metrics, with the same test /api/Providers
/// uses. Each test labels its gauges with its own provider key, so tests running side by side never share a series.
/// </summary>
public class BrokerSessionMetricsTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task A_valid_Dhan_session_reads_signed_in_with_its_24_hour_end()
    {
        var label = Label();
        var issued = Now.AddHours(-2);
        BrokerSessionMetrics.Publish(label, Session("dhan", issued), Now);

        Assert.Equal(1, BrokerSessionMetrics.SignedIn.WithLabels(label).Value);
        Assert.Equal(new DateTimeOffset(issued.AddHours(24)).ToUnixTimeSeconds(), BrokerSessionMetrics.ExpiresAt.WithLabels(label).Value);
        Assert.Contains($"algotrading_broker_session_expires_timestamp_seconds{{provider=\"{label}\"}}", await Page());
    }

    [Fact]
    public void A_session_past_its_end_reads_not_signed_in()
    {
        var label = Label();
        BrokerSessionMetrics.Publish(label, Session("dhan", Now.AddHours(-25)), Now);

        Assert.Equal(0, BrokerSessionMetrics.SignedIn.WithLabels(label).Value);
    }

    [Fact]
    public void A_token_the_broker_refused_reads_not_signed_in_though_its_end_is_still_ahead()
    {
        var label = Label();
        var session = Session("dhan", Now.AddHours(-1));
        session.AccessToken = string.Empty;

        BrokerSessionMetrics.Publish(label, session, Now);

        Assert.Equal(0, BrokerSessionMetrics.SignedIn.WithLabels(label).Value);
        Assert.Equal(new DateTimeOffset(Now.AddHours(23)).ToUnixTimeSeconds(), BrokerSessionMetrics.ExpiresAt.WithLabels(label).Value);
    }

    [Fact]
    public async Task No_session_reads_not_signed_in_with_no_end_on_the_page()
    {
        var label = Label();
        BrokerSessionMetrics.Publish(label, Session("dhan", Now), Now);
        BrokerSessionMetrics.Publish(label, null, Now);

        Assert.Equal(0, BrokerSessionMetrics.SignedIn.WithLabels(label).Value);
        Assert.DoesNotContain($"algotrading_broker_session_expires_timestamp_seconds{{provider=\"{label}\"}}", await Page());
    }

    [Fact]
    public async Task Only_daily_sign_in_brokers_are_read()
    {
        var daily = Label();
        var keyed = Label();
        var store = new Store { [daily] = Session("dhan", Now.AddHours(-1)), [keyed] = Session("dhan", Now.AddHours(-1)) };
        var metrics = Metrics(store, (daily, ProviderAuthKind.OAuthDaily), (keyed, ProviderAuthKind.ApiKey));

        await metrics.RefreshAsync(CancellationToken.None);

        Assert.Equal(1, BrokerSessionMetrics.SignedIn.WithLabels(daily).Value);
        Assert.Equal([daily], store.Asked);
    }

    [Fact]
    public async Task A_failed_read_takes_the_gauges_off_the_page_instead_of_leaving_the_last_answer()
    {
        var label = Label();
        var store = new Store { [label] = Session("dhan", Now.AddHours(-1)) };
        var time = new Clock(new DateTimeOffset(Now));
        var metrics = Metrics(store, time, (label, ProviderAuthKind.OAuthDaily));

        await metrics.RefreshAsync(CancellationToken.None);
        Assert.Contains($"algotrading_broker_signed_in{{provider=\"{label}\"}} 1", await Page());

        store.Broken = true;
        time.Advance(BrokerSessionMetrics.MinInterval);
        await metrics.RefreshAsync(CancellationToken.None);

        var page = await Page();
        Assert.DoesNotContain($"algotrading_broker_signed_in{{provider=\"{label}\"}}", page);
        Assert.DoesNotContain($"algotrading_broker_session_expires_timestamp_seconds{{provider=\"{label}\"}}", page);
    }

    [Fact]
    public async Task Scrapes_closer_together_than_the_interval_read_once()
    {
        var label = Label();
        var store = new Store { [label] = Session("dhan", Now) };
        var metrics = Metrics(store, (label, ProviderAuthKind.OAuthDaily));

        await metrics.RefreshAsync(CancellationToken.None);
        await metrics.RefreshAsync(CancellationToken.None);

        Assert.Single(store.Asked);
    }

    private static string Label() => $"test-{Guid.NewGuid():N}";

    private static BrokerSession Session(string providerKey, DateTime issuedUtc) => new()
    {
        ProviderKey = providerKey,
        BrokerName = providerKey.ToUpperInvariant(),
        AccessToken = "token",
        IsActive = true,
        CreatedUtc = issuedUtc,
        UpdatedUtc = issuedUtc,
    };

    private static async Task<string> Page()
    {
        using var stream = new MemoryStream();
        await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static BrokerSessionMetrics Metrics(Store store, params (string Key, ProviderAuthKind Auth)[] providers)
        => Metrics(store, new Clock(new DateTimeOffset(Now)), providers);

    private static BrokerSessionMetrics Metrics(Store store, TimeProvider time, params (string Key, ProviderAuthKind Auth)[] providers)
    {
        var services = new ServiceCollection()
            .AddSingleton<IBrokerSessionStore>(store)
            .AddSingleton<IProviderCatalog>(new Catalog(providers))
            .BuildServiceProvider();
        return new BrokerSessionMetrics(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BrokerSessionMetrics>.Instance, time);
    }

    private sealed class Catalog((string Key, ProviderAuthKind Auth)[] providers) : IProviderCatalog
    {
        public IReadOnlyList<ProviderDescriptor> Descriptors { get; } = providers
            .Select(p => new ProviderDescriptor(p.Key, p.Key, ProviderKind.Data, p.Auth, new ProviderCapabilities()))
            .ToList();

        public ProviderDescriptor? Find(string providerKey) => Descriptors.FirstOrDefault(d => d.Key == providerKey);
    }

    private sealed class Store : Dictionary<string, BrokerSession>, IBrokerSessionStore
    {
        public bool Broken { get; set; }
        public List<string> Asked { get; } = new();

        public Task<BrokerSession?> GetForProviderAsync(string providerKey, CancellationToken cancellationToken = default)
        {
            if (Broken) throw new InvalidOperationException("the database is down");
            Asked.Add(providerKey);
            return Task.FromResult(TryGetValue(providerKey, out var session) ? session : null);
        }

        public Task<BrokerSession?> GetCurrentAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BrokerSession?> GetForAccountAsync(long brokerAccountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAccountAsync(long brokerAccountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BrokerSession?> GetLastForProviderAsync(string providerKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> MarkTokenRefusedAsync(string providerKey, string accessToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(BrokerSession session, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAsync(string? providerKey = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
