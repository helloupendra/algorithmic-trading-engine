using System.Net;
using System.Text;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.MarketData;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Domain.ValueObjects;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlgoTrading.UnitTests;

/// <summary>
/// What the Technical Data and Company Info tests share: Dhan behind a fake transport,
/// the instrument map, the history sync, the calendar and the clock, none of them real.
/// </summary>
internal static class DhanTestKit
{
    public static DateTime Ist(DateOnly day, int h, int mi, int s = 0)
        => new DateTime(day.Year, day.Month, day.Day, h, mi, s, DateTimeKind.Utc).AddMinutes(-330);

    public static TradingDbContext Db() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"dhan-kit-{Guid.NewGuid():N}").Options);

    /// <summary>Weekdays trade, 09:15–15:30 IST (derivatives to 15:45 from 7 Dec 2026); no holidays.</summary>
    public static IMarketSessionService Sessions() => new AlgoTrading.Infrastructure.Services.MarketSessionService(new NoHolidays());

    public static DhanApiClient ApiOver(HttpMessageHandler transport) => new(
        Options.Create(new DhanSettings { AccessToken = "test-token" }), new Credentials(),
        RecapClockTests.Inert<IBrokerSessionStore>.Create(), new Factory(transport),
        new DhanRateGate(Enum.GetValues<DhanRateClass>().ToDictionary(c => c, _ => TimeSpan.Zero)), NullLogger<DhanApiClient>.Instance);

    public sealed class SettingsMonitor(DhanSettings value) : IOptionsMonitor<DhanSettings>
    {
        public DhanSettings CurrentValue => value;
        public DhanSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<DhanSettings, string?> listener) => null;
    }

    /// <summary>A clock the test moves.</summary>
    public sealed class Clock(DateTime utc) : TimeProvider
    {
        public DateTime UtcNow { get; set; } = utc;
        public override DateTimeOffset GetUtcNow() => new(UtcNow, TimeSpan.Zero);
    }

    /// <summary>Dhan: answers each request body with what <paramref name="answer"/> says, and keeps every body and path.</summary>
    public sealed class Transport(Func<string, string, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public Transport(Func<string, (HttpStatusCode Status, string Body)> answer) : this((_, body) => answer(body)) { }

        public List<(string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            string path = request.RequestUri!.AbsolutePath;
            lock (Requests) Requests.Add((path, body));
            var (status, text) = answer(path, body);
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>The instrument import's rows, as a dictionary.</summary>
    public sealed class Mapper(Dictionary<string, string> rows) : ISymbolMapper
    {
        public Task<string> ToVendorAsync(string canonicalSymbol, string providerKey, CancellationToken cancellationToken = default)
            => Task.FromResult(rows.GetValueOrDefault(canonicalSymbol, canonicalSymbol));

        public Task<string> FromVendorAsync(string vendorSymbol, string providerKey, CancellationToken cancellationToken = default)
            => Task.FromResult(vendorSymbol);

        public Task<IReadOnlyDictionary<string, string>> ToVendorManyAsync(IReadOnlyCollection<string> canonicalSymbols, string providerKey, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<string, string>>(canonicalSymbols.Where(rows.ContainsKey).ToDictionary(s => s, s => rows[s]));

        public Task MapAsync(string canonicalSymbol, string providerKey, string vendorSymbol, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>The platform's history sync: records each request, and runs <paramref name="onSync"/> as if the vendor's bars had been stored.</summary>
    public sealed class History(Action<SyncHistoryRequest>? onSync = null) : IMarketDataService
    {
        public List<SyncHistoryRequest> Syncs { get; } = [];

        public Task<IReadOnlyList<CandleResponse>> SyncHistoryAsync(SyncHistoryRequest request, CancellationToken cancellationToken = default)
        {
            Syncs.Add(request);
            onSync?.Invoke(request);
            return Task.FromResult<IReadOnlyList<CandleResponse>>([]);
        }

        public Task<IReadOnlyList<CandleResponse>> GetStoredHistoryAsync(GetStoredCandlesRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>The host's environment, which the API host would add: the history sync's option calendar reads it.</summary>
    public sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "AlgoTrading.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoHolidays : IMarketCalendar
    {
        public bool IsLoaded => true;
        public MarketHoliday? HolidayOn(string exchange, DateOnly date) => null;
        public MarketSpecialSession? SpecialSessionOn(string exchange, DateOnly date) => null;
        public bool HasYear(string exchange, int year) => true;
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Credentials : IBrokerCredentialsProvider
    {
        public Task<BrokerCredentials> GetAsync(string providerKey, long? brokerAccountId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new BrokerCredentials("1100000001", string.Empty, string.Empty, null, "test", null, null));

        public Task SaveAsync(string providerKey, string clientId, string secretKey, string redirectUri, string updatedBy,
            string? tradingPin = null, long? brokerAccountId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
