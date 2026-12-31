using System.Net;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.MarketIntel;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Domain.ValueObjects;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The index movers read Dhan's quotes while the market is open: until 31 Dec
/// 2026 they were public quotes kept for five minutes, on a page that said live.
/// </summary>
public class IndexMoversLiveQuotesTests
{
    private const string TwoShares =
        """{"data":{"NSE_EQ":{"11":{"last_price":110,"net_change":10},"22":{"last_price":95,"net_change":-5}}}}""";

    [Fact]
    public async Task An_open_market_is_read_from_Dhan_in_one_call_and_a_Sensex_share_by_its_NSE_price()
    {
        var transport = new Transport(TwoShares);
        var movers = await Service(transport, open: true).GetMoversAsync("SENSEX");

        Assert.Equal(MoverSources.Dhan, movers.Source);
        var gainer = Assert.Single(movers.Gainers);
        Assert.Equal(("BSE:UP", 110m, 100m, 10m), (gainer.Symbol, gainer.LastPrice, gainer.PreviousClose, gainer.ChangePercent));
        Assert.Equal(-5m, Assert.Single(movers.Losers).ChangePercent);
        Assert.Equal((1, 0), (transport.DhanCalls, transport.PublicCalls));
    }

    [Fact]
    public async Task A_closed_market_keeps_the_public_quotes_and_asks_Dhan_nothing()
    {
        var transport = new Transport(TwoShares);
        var movers = await Service(transport, open: false).GetMoversAsync("SENSEX");

        Assert.Equal(MoverSources.PublicQuotes, movers.Source);
        Assert.Equal(2, movers.Gainers.Count);
        Assert.Equal((0, 2), (transport.DhanCalls, transport.PublicCalls));
    }

    [Fact]
    public async Task Half_an_index_is_not_ranked_so_the_public_quotes_stand_in()
    {
        var transport = new Transport("""{"data":{"NSE_EQ":{"11":{"last_price":110,"net_change":10}}}}""");
        var movers = await Service(transport, open: true).GetMoversAsync("SENSEX");

        Assert.Equal(MoverSources.PublicQuotes, movers.Source);
        Assert.Equal((1, 2), (transport.DhanCalls, transport.PublicCalls));
    }

    [Theory]
    [InlineData("BSE:M&M", "NSE:M&M-EQ")]
    [InlineData("NSE:BAJAJ-AUTO-EQ", "NSE:BAJAJ-AUTO-EQ")]
    public void Only_a_BSE_share_is_quoted_elsewhere(string symbol, string quotedAs)
        => Assert.Equal(quotedAs, DhanDayQuotes.QuotedAs(symbol));

    private static MarketIntelService Service(Transport transport, bool open)
    {
        var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>()
            .UseInMemoryDatabase($"movers-{Guid.NewGuid():N}").Options);
        db.EquityGroups.Add(new EquityGroup { Id = 1, Name = "SENSEX", DisplayName = "Sensex" });
        db.EquityGroupMembers.AddRange(
            new EquityGroupMember { EquityGroupId = 1, Symbol = "BSE:UP", IsEnabled = true },
            new EquityGroupMember { EquityGroupId = 1, Symbol = "BSE:DOWN", IsEnabled = true });
        db.SaveChanges();

        var gate = new DhanRateGate(Enum.GetValues<DhanRateClass>().ToDictionary(c => c, _ => TimeSpan.Zero));
        var api = new DhanApiClient(Options.Create(new DhanSettings { AccessToken = "test-movers-token" }), new Credentials(),
            RecapClockTests.Inert<IBrokerSessionStore>.Create(), new Factory(transport), gate, NullLogger<DhanApiClient>.Instance);
        var quotes = new DhanDayQuotes(api, new Mapper(), new Calendar(open), NullLogger<DhanDayQuotes>.Instance);
        return new MarketIntelService(
            new Factory(transport), new MemoryCache(new MemoryCacheOptions()), db, NullLogger<MarketIntelService>.Instance, quotes);
    }

    private sealed class Calendar(bool open) : IMarketSessionService
    {
        public bool IsMarketOpen(DateTime utcNow, string exchange, string segment) => open;
        public MarketSessionInfo GetSessionInfo(DateTime utcNow, string exchange, string segment) => throw new NotSupportedException();
        public DateTime GetNextMarketOpenUtc(DateTime utcNow, string exchange, string segment) => throw new NotSupportedException();
    }

    private sealed class Credentials : IBrokerCredentialsProvider
    {
        public Task<BrokerCredentials> GetAsync(string providerKey, long? brokerAccountId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new BrokerCredentials("test-client", "", "", null, "test", null, null));
        public Task SaveAsync(string providerKey, string clientId, string secretKey, string redirectUri, string updatedBy, string? tradingPin = null, long? brokerAccountId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Mapper : ISymbolMapper
    {
        private static readonly Dictionary<string, string> Known = new()
        {
            ["NSE:UP-EQ"] = "NSE_EQ:11:EQUITY",
            ["NSE:DOWN-EQ"] = "NSE_EQ:22:EQUITY",
        };

        public Task<IReadOnlyDictionary<string, string>> ToVendorManyAsync(IReadOnlyCollection<string> canonicalSymbols, string providerKey, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<string, string>>(Known.Where(k => canonicalSymbols.Contains(k.Key)).ToDictionary(k => k.Key, k => k.Value));
        public Task<string> ToVendorAsync(string canonicalSymbol, string providerKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> FromVendorAsync(string vendorSymbol, string providerKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MapAsync(string canonicalSymbol, string providerKey, string vendorSymbol, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Transport(string dhanAnswer) : HttpMessageHandler
    {
        private int _dhanCalls;
        private int _publicCalls;
        public int DhanCalls => _dhanCalls;
        public int PublicCalls => _publicCalls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body;
            if (request.RequestUri!.AbsolutePath.EndsWith("/marketfeed/quote", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _dhanCalls);
                body = dhanAnswer;
            }
            else
            {
                Interlocked.Increment(ref _publicCalls);
                body = """{"chart":{"result":[{"meta":{"regularMarketPrice":101,"chartPreviousClose":100}}]}}""";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
