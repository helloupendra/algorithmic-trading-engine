using AlgoTrading.Application.Exceptions;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Providers;
using AlgoTrading.Contracts.MarketData;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// History sync asks Dhan first and FYERS after it, and passes a refusal or an
/// empty answer on to the next vendor.
/// </summary>
/// <remarks>
/// On 2 Dec 2026 Dhan (the paid data plan, signed in by itself at 08:00) fed the
/// desk while FYERS waited for the owner's sign-in, and every history request
/// still went to FYERS alone: Ghost V2 waited 20 minutes for its warm-up and
/// started with no history, and the nightly archive's index candles came from
/// FYERS or not at all.
/// </remarks>
public class HistoryVendorOrderTests
{
    private const string Nifty = "NSE:NIFTY50-INDEX";

    [Fact]
    public void Dhan_goes_first_and_the_rest_keep_the_routers_order()
    {
        var chain = new[] { Vendor("fyers"), Vendor("truedata"), Vendor("dhan"), Vendor("angel") };

        var order = HistoryVendorOrder.Arrange(chain, HistoryVendorOrder.First(configuration: null));

        Assert.Equal(["dhan", "fyers", "truedata", "angel"], order.Select(v => v.Descriptor.Key));
    }

    [Fact]
    public void The_setting_names_the_order_and_an_empty_one_keeps_the_routers()
    {
        var chain = new[] { Vendor("fyers"), Vendor("dhan"), Vendor("angel") };

        Assert.Equal(["angel", "dhan", "fyers"],
            HistoryVendorOrder.Arrange(chain, HistoryVendorOrder.First(Settings(" angel , DHAN "))).Select(v => v.Descriptor.Key));
        Assert.Equal(["fyers", "dhan", "angel"],
            HistoryVendorOrder.Arrange(chain, HistoryVendorOrder.First(Settings(""))).Select(v => v.Descriptor.Key));
    }

    [Fact]
    public void A_store_backed_connector_is_asked_only_when_nothing_else_is_there()
    {
        var replay = Vendor("replay", servesFromStore: true);

        Assert.Equal(["dhan", "fyers"],
            HistoryVendorOrder.Arrange([replay, Vendor("fyers"), Vendor("dhan")], ["dhan"]).Select(v => v.Descriptor.Key));
        Assert.Equal(["replay"], HistoryVendorOrder.Arrange([replay], ["dhan"]).Select(v => v.Descriptor.Key));
    }

    [Fact]
    public async Task Dhan_answers_and_FYERS_is_never_asked()
    {
        var dhan = Vendor("dhan", bars: 3);
        var fyers = Vendor("fyers", error: new VendorNotConnectedException("fyers", "No valid FYERS session"));
        var store = new Store();

        var candles = await Service(store, fyers, dhan).SyncHistoryAsync(Request());

        Assert.Equal(3, candles.Count);
        Assert.Equal(1, dhan.Calls);
        Assert.Equal(0, fyers.Calls);
        Assert.Equal(("dhan", 3), (store.SourceKey, store.Rows));
    }

    [Fact]
    public async Task A_Dhan_without_a_token_hands_the_request_to_FYERS()
    {
        var dhan = Vendor("dhan", error: new InvalidOperationException("Dhan is not signed in. Press Connect on the Dhan connector page"));
        var fyers = Vendor("fyers", bars: 2);
        var store = new Store();

        var candles = await Service(store, fyers, dhan).SyncHistoryAsync(Request());

        Assert.Equal(2, candles.Count);
        Assert.Equal(("fyers", 2), (store.SourceKey, store.Rows));
    }

    [Fact]
    public async Task An_empty_Dhan_answer_is_passed_on_and_an_empty_day_everywhere_is_no_error()
    {
        var store = new Store();
        var candles = await Service(store, Vendor("fyers", bars: 4), Vendor("dhan", bars: 0)).SyncHistoryAsync(Request());
        Assert.Equal(("fyers", 4), (store.SourceKey, candles.Count));

        var nothing = await Service(new Store(), Vendor("fyers", error: new InvalidOperationException("No valid FYERS session")), Vendor("dhan", bars: 0))
            .SyncHistoryAsync(Request());
        Assert.Empty(nothing);
    }

    [Fact]
    public async Task When_every_vendor_refuses_the_caller_gets_what_the_routers_first_choice_said()
    {
        // As before Dhan went first: the backfill's 409 names FYERS's sign-in page.
        var dhan = Vendor("dhan", error: new InvalidOperationException("Dhan is not signed in."));
        var fyers = Vendor("fyers", error: new VendorNotConnectedException("fyers", "No valid FYERS session"));

        var thrown = await Assert.ThrowsAsync<VendorNotConnectedException>(() => Service(new Store(), fyers, dhan).SyncHistoryAsync(Request()));

        Assert.Equal("fyers", thrown.ProviderKey);
        Assert.Equal((1, 1), (dhan.Calls, fyers.Calls));
    }

    [Fact]
    public async Task An_expired_contract_still_reads_as_FYERS_invalid_symbol()
    {
        // The backtest feed reads "Invalid symbol" as "no history for this contract", not as a failed sync.
        var dhan = Vendor("dhan", error: new ProviderSymbolRejectedException("dhan", "NSE:NIFTY25D0925000CE", "no Dhan security id is known"));
        var fyers = Vendor("fyers", error: new InvalidOperationException("FYERS history API failed. HTTP 422: Invalid symbol provided"));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(new Store(), fyers, dhan).SyncHistoryAsync(Request()));

        Assert.Contains("Invalid symbol", thrown.Message);
    }

    [Fact]
    public async Task A_single_vendor_refusal_reaches_the_caller_unchanged()
    {
        var fyers = Vendor("fyers", error: new VendorNotConnectedException("fyers", "No valid FYERS session"));

        var thrown = await Assert.ThrowsAsync<VendorNotConnectedException>(() => Service(new Store(), fyers).SyncHistoryAsync(Request()));

        Assert.Equal("fyers", thrown.ProviderKey);
    }

    private static SyncHistoryRequest Request() => new()
    {
        Symbol = Nifty,
        Resolution = "1",
        FromDate = new DateOnly(2026, 12, 1),
        ToDate = new DateOnly(2026, 12, 1),
    };

    private static MarketDataService Service(Store store, params FakeVendor[] chain) =>
        new(new Chain(chain), store, NewDb(), NullLogger<MarketDataService>.Instance);

    private static IConfiguration Settings(string historyFirst) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [HistoryVendorOrder.SettingKey] = historyFirst }).Build();

    private static FakeVendor Vendor(string key, int bars = 0, Exception? error = null, bool servesFromStore = false) =>
        new(key, bars, error, servesFromStore);

    private static TradingDbContext NewDb() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"history-order-{Guid.NewGuid():N}").Options);

    private sealed class FakeVendor(string key, int bars, Exception? error, bool servesFromStore) : IMarketDataProvider
    {
        public int Calls { get; private set; }

        public ProviderDescriptor Descriptor { get; } = new(key, key, ProviderKind.Data, ProviderAuthKind.None,
            new ProviderCapabilities { History = true, ServesFromPlatformStore = servesFromStore });

        public Task<IReadOnlyList<ProviderHistoryBar>> GetHistoryAsync(string canonicalSymbol, string resolution, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (error is not null) throw error;
            var start = new DateTime(2026, 12, 1, 3, 45, 0, DateTimeKind.Utc);
            IReadOnlyList<ProviderHistoryBar> answer = Enumerable.Range(0, bars)
                .Select(i => new ProviderHistoryBar { TimestampUtc = start.AddMinutes(i), Open = 1, High = 2, Low = 0.5m, Close = 1.5m })
                .ToList();
            return Task.FromResult(answer);
        }
    }

    private sealed class Chain(IReadOnlyList<IMarketDataProvider> chain) : IProviderRouter
    {
        public Task<IReadOnlyList<IMarketDataProvider>> ResolveDataChainAsync(ProviderCapability capability, string? segment = null, CancellationToken cancellationToken = default)
            => Task.FromResult(chain);
        public Task<IMarketDataProvider> ResolveDataAsync(ProviderCapability capability, string? segment = null, CancellationToken cancellationToken = default)
            => Task.FromResult(chain[0]);
        public Task<IBrokerProvider> ResolveBrokerAsync(long? brokerAccountId = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class Store : IHistoricalCandleStore
    {
        public string? SourceKey { get; private set; }
        public int Rows { get; private set; }

        public Task<CandleUpsertResult> UpsertAsync(string symbol, string resolution, IReadOnlyList<ProviderHistoryBar> candles, string sourceKey, CancellationToken cancellationToken = default)
        {
            SourceKey = sourceKey;
            Rows = candles.Count;
            return Task.FromResult(new CandleUpsertResult());
        }
    }
}
