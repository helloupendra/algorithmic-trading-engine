using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using AlgoTrading.Api.Services.LiveTrading;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Providers;
using AlgoTrading.Infrastructure.Providers.Upstox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static AlgoTrading.UnitTests.PortfolioTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The Upstox order path, part two: the day's instrument list, the desk's rules
/// every order passes, and the order calls. Every Upstox answer is made up in
/// Upstox's documented shape; no test reaches a network.
/// </summary>
public class UpstoxOrderTests
{
    private static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);

    // -------------------------------------------------------- the instruments

    [Fact]
    public async Task Only_index_options_are_kept_with_their_IST_expiry_and_a_rupee_tick()
    {
        string json = "[" + string.Join(",",
            Option("NSE_FO|1001", "NIFTY", 22, 26000, "CE", weekly: true),
            Option("NSE_FO|1002", "NIFTY", 29, 26000, "CE", weekly: false),
            Option("NSE_FO|2001", "RELIANCE", 29, 1500, "CE", weekly: false),
            """{"segment":"NSE_INDEX","name":"Nifty 50","exchange":"NSE","instrument_type":"INDEX","instrument_key":"NSE_INDEX|Nifty 50","exchange_token":26000,"trading_symbol":"NIFTY"}""",
            """{"segment":"NSE_FO","instrument_type":"FUT","underlying_symbol":"NIFTY","instrument_key":"NSE_FO|3001","expiry":1798568999000,"lot_size":65,"trading_symbol":"NIFTY FUT"}""") + "]";

        var kept = await UpstoxInstruments.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), default);

        Assert.Equal(["NSE_FO|1001", "NSE_FO|1002"], kept.Select(i => i.InstrumentKey));
        var weekly = kept[0];
        Assert.Equal(new DateOnly(2026, 12, 22), weekly.Expiry);
        Assert.Equal(0.05m, weekly.TickSize);
        Assert.Equal(65, weekly.LotSize);
        Assert.Equal(1755, weekly.FreezeQuantity);
        Assert.True(weekly.Weekly);
    }

    /// <summary>
    /// Upstox's file server refuses a request with no User-Agent (HTTP 403), and
    /// .NET sends none by itself: found on the desk on 29 Dec 2026, where no
    /// contract could be looked up. Built through the real registration.
    /// </summary>
    [Fact]
    public async Task The_registered_client_names_itself_so_upstox_does_not_refuse_the_list()
    {
        string nse = "[" + Option("NSE_FO|1001", "NIFTY", 22, 26000, "CE", weekly: true) + "]";
        var server = new RefusesTheNameless(Gz(nse), Gz("[]"));
        var services = new ServiceCollection().AddLogging();
        services.AddUpstoxProvider(new ConfigurationBuilder().Build(), new ProviderCatalogSeed(), new ProviderCredentialFallbacks());
        services.AddHttpClient(UpstoxInstruments.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => server);
        using var provider = services.BuildServiceProvider();

        var found = await provider.GetRequiredService<UpstoxInstruments>().ResolveAsync("NSE:NIFTY26D2226000CE", default);

        Assert.Equal("NSE_FO|1001", found?.InstrumentKey);
        Assert.Equal(2, server.Names.Count); // NSE's list and BSE's
        Assert.All(server.Names, name => Assert.Equal(UpstoxInstruments.UserAgent, name));
    }

    /// <summary>assets.upstox.com as it answers: HTTP 403 without a User-Agent, else the list asked for.</summary>
    private sealed class RefusesTheNameless(byte[] nse, byte[] bse) : HttpMessageHandler
    {
        public readonly List<string> Names = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string name = request.Headers.UserAgent.ToString();
            Names.Add(name);
            return Task.FromResult(name.Length == 0
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(request.RequestUri!.AbsolutePath.Contains("BSE") ? bse : nse),
                });
        }
    }

    [Theory]
    [InlineData("NSE:NIFTY26D2226000CE", "NSE_FO|1001")] // weekly: names its day
    [InlineData("NSE:NIFTY26DEC26000CE", "NSE_FO|1002")] // monthly: the month's last expiry
    [InlineData("NSE:NIFTY26D2226000PE", "NSE_FO|1003")]
    [InlineData("BSE:SENSEX26D2485000CE", "BSE_FO|9001")]
    [InlineData("NSE:NIFTY26D2226100CE", null)]          // no such strike
    [InlineData("NSE:NIFTY26DECFUT", null)]              // not an option
    [InlineData("NSE:RELIANCE26DEC1500CE", null)]        // not an index
    public void A_desk_symbol_resolves_to_its_upstox_contract(string symbol, string? key)
    {
        var lookup = new UpstoxInstruments.Lookup(
        [
            Instrument("NSE_FO|1001", "NIFTY", 22, 26000, "CE", weekly: true),
            Instrument("NSE_FO|1002", "NIFTY", 29, 26000, "CE", weekly: false),
            Instrument("NSE_FO|1003", "NIFTY", 22, 26000, "PE", weekly: true),
            Instrument("BSE_FO|9001", "SENSEX", 24, 85000, "CE", weekly: true, segment: "BSE_FO"),
        ], DateTime.UtcNow);

        Assert.Equal(key, lookup.Resolve(symbol)?.InstrumentKey);
    }

    [Theory]
    [InlineData(21, 6, 0, 21, 7, 0, true)]    // read before today's list was built
    [InlineData(21, 6, 40, 21, 15, 0, false)] // today's list
    [InlineData(20, 10, 0, 21, 5, 0, false)]  // before 06:30 yesterday's list is still the newest
    [InlineData(20, 10, 0, 21, 6, 30, true)]
    public void The_list_is_read_again_once_upstox_has_built_the_days(int readDay, int readH, int readM, int nowDay, int nowH, int nowM, bool stale)
    {
        static DateTime At(int d, int h, int m) => new DateTimeOffset(2026, 12, d, h, m, 0, Ist).UtcDateTime;
        Assert.Equal(stale, UpstoxInstruments.IsStale(At(readDay, readH, readM), At(nowDay, nowH, nowM)));
    }

    // ---------------------------------------------------------- the rules

    private static readonly UpstoxInstrument Nifty = Instrument("NSE_FO|1001", "NIFTY", 22, 26000, "CE", weekly: true);

    [Fact]
    public void Two_lots_on_the_tick_pass_and_come_back_in_units()
    {
        var on = new UpstoxOrderSettings { Enabled = true };
        Assert.Equal(130, UpstoxOrderGuard.Check(new("NSE:NIFTY26D2226000CE", "BUY", 2, 120.05m), Nifty, on, 0));
    }

    [Theory]
    [InlineData(false, "BUY", 1, 120.05, 0, "switched off")]
    [InlineData(true, "SHORT", 1, 120.05, 0, "BUY or a SELL")]
    [InlineData(true, "BUY", 3, 120.05, 0, "1 to 2 lots")]
    [InlineData(true, "BUY", 0, 120.05, 0, "1 to 2 lots")]
    [InlineData(true, "BUY", 1, 0, 0, "above zero")]
    [InlineData(true, "BUY", 1, 120.03, 0, "tick")]
    [InlineData(true, "BUY", 1, 120.05, 40, "most allowed")]
    [InlineData(true, "BUY", 1, 120.05, 0, "closes a long", 130.0)]
    [InlineData(true, "SELL", 1, 120.05, 0, "under its trigger", 120.05)]
    [InlineData(true, "SELL", 1, 120.05, 0, "tick", 130.03)]
    [InlineData(true, "SELL", 1, 120.05, 30, "kept for exits", 130.0)]
    public void Each_rule_refuses_before_anything_is_sent(bool enabled, string side, int lots, double price, int placedToday, string words, double trigger = 0)
    {
        var settings = new UpstoxOrderSettings { Enabled = enabled };
        var ex = Assert.Throws<UpstoxOrderRefusedException>(() =>
            UpstoxOrderGuard.Check(new("NSE:NIFTY26D2226000CE", side, lots, (decimal)price, trigger > 0 ? (decimal)trigger : null), Nifty, settings, placedToday));
        Assert.Contains(words, ex.Message);
    }

    [Fact]
    public void A_contract_upstox_does_not_list_is_refused()
    {
        var ex = Assert.Throws<UpstoxOrderRefusedException>(() =>
            UpstoxOrderGuard.Check(new("NSE:RELIANCE26DEC1500CE", "BUY", 1, 10m), null, new UpstoxOrderSettings { Enabled = true }, 0));
        Assert.Contains("index option", ex.Message);
    }

    [Theory]
    [InlineData(130, 0, "short")]
    [InlineData(130, 65, "more than")]
    [InlineData(130, -65, "short")]
    public void A_sell_never_sells_more_than_is_held_long(int quantity, int held, string words)
    {
        var ex = Assert.Throws<UpstoxOrderRefusedException>(() => UpstoxOrderGuard.CheckSell(quantity, held, "NIFTY 26000 CE"));
        Assert.Contains(words, ex.Message);
        UpstoxOrderGuard.CheckSell(130, 130, "NIFTY 26000 CE");
        Assert.Contains("beside open SELL orders", Assert.Throws<UpstoxOrderRefusedException>(() => UpstoxOrderGuard.CheckSell(130, 195, "NIFTY 26000 CE", 130)).Message);
        UpstoxOrderGuard.CheckSell(130, 195, "NIFTY 26000 CE", 65);
    }

    // ------------------------------------------------------------ the calls

    private const string Placed = """{"status":"success","data":{"order_ids":["1644490272000"]},"metadata":{"latency":30}}""";

    [Fact]
    public async Task With_orders_off_nothing_is_sent_not_even_for_the_instrument_list()
    {
        var kit = new Kit(enabled: false);
        await Assert.ThrowsAsync<UpstoxOrderRefusedException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "BUY", 1, 120m), default));
        Assert.Equal(0, kit.Http.InstrumentReads);
        Assert.Empty(kit.Upstox.Requests);
    }

    [Fact]
    public async Task A_buy_is_one_limit_order_in_units_on_the_order_host()
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxOrderClient.PlacePath, HttpStatusCode.OK, Placed);

        var placed = await kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "buy", 2, 120.05m), default);

        var seen = Assert.Single(kit.Upstox.Requests);
        Assert.Equal("POST", seen.Method);
        Assert.Equal("https://api-hft.upstox.com/v3/order/place", seen.Url);
        Assert.Equal("Bearer fixture-upstox-access", seen.Headers["Authorization"]);
        Assert.False(seen.Headers.ContainsKey("X-Algo-Name"));

        using var body = JsonDocument.Parse(seen.Body!);
        var b = body.RootElement;
        Assert.Equal(130, b.GetProperty("quantity").GetInt32());
        Assert.Equal("LIMIT", b.GetProperty("order_type").GetString());
        Assert.Equal("BUY", b.GetProperty("transaction_type").GetString());
        Assert.Equal("I", b.GetProperty("product").GetString());
        Assert.Equal("DAY", b.GetProperty("validity").GetString());
        Assert.Equal("NSE_FO|1001", b.GetProperty("instrument_token").GetString());
        Assert.Equal(120.05m, b.GetProperty("price").GetDecimal());
        Assert.False(b.GetProperty("slice").GetBoolean());
        Assert.StartsWith("ofno-", b.GetProperty("tag").GetString());
        Assert.True(b.GetProperty("tag").GetString()!.Length <= 40);

        Assert.Equal(["1644490272000"], placed.OrderIds);
        Assert.Equal(b.GetProperty("tag").GetString(), placed.Tag);
        Assert.Equal(1, kit.Orders.PlacedToday);
    }

    [Fact]
    public async Task An_algo_name_goes_in_its_header_when_one_is_set()
    {
        var kit = new Kit(algoName: "openfno-desk");
        kit.Upstox.On("POST", UpstoxOrderClient.PlacePath, HttpStatusCode.OK, Placed);
        await kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "BUY", 1, 120m), default);
        Assert.Equal("openfno-desk", Assert.Single(kit.Upstox.Requests).Headers["X-Algo-Name"]);
    }

    [Fact]
    public async Task A_sell_is_checked_against_the_positions_and_never_opens_a_short()
    {
        var kit = new Kit();
        kit.Upstox.On("GET", UpstoxOrderClient.OrderBookPath, HttpStatusCode.OK, """{"status":"success","data":[]}""")
            .On("GET", UpstoxOrderClient.OrderBookPath, HttpStatusCode.OK, """{"status":"success","data":[]}""")
            .On("GET", UpstoxApiClient.PositionsPath, HttpStatusCode.OK, """{"status":"success","data":[]}""")
            .On("GET", UpstoxApiClient.PositionsPath, HttpStatusCode.OK,
                """{"status":"success","data":[{"instrument_token":"NSE_FO|1001","trading_symbol":"NIFTY 26000 CE","product":"I","quantity":130}]}""")
            .On("POST", UpstoxOrderClient.PlacePath, HttpStatusCode.OK, Placed);

        await Assert.ThrowsAsync<UpstoxOrderRefusedException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "SELL", 2, 150m), default));
        Assert.DoesNotContain(kit.Upstox.Requests, r => r.Method == "POST");

        var placed = await kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "SELL", 2, 150m), default);
        Assert.Equal("SELL", placed.Side);
        Assert.Single(kit.Upstox.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task A_stop_loss_order_goes_with_its_trigger_and_the_tag_noted_before()
    {
        var kit = new Kit();
        string held = """{"status":"success","data":[{"instrument_token":"NSE_FO|1001","trading_symbol":"NIFTY 26000 CE","product":"I","quantity":130}]}""";
        kit.Upstox.On("GET", UpstoxOrderClient.OrderBookPath, HttpStatusCode.OK, """{"status":"success","data":[]}""")
            .On("GET", UpstoxApiClient.PositionsPath, HttpStatusCode.OK, held)
            .On("POST", UpstoxOrderClient.PlacePath, HttpStatusCode.OK, Placed);

        var placed = await kit.Orders.PlaceStopLossAsync(new("NSE:NIFTY26D2226000CE", "SELL", 2, 48m, 60m), "ofno-0123456789ab", default);

        Assert.Equal("ofno-0123456789ab", placed.Tag);
        using var body = System.Text.Json.JsonDocument.Parse(kit.Upstox.Requests.Single(r => r.Method == "POST").Body!);
        var b = body.RootElement;
        Assert.Equal(("SL", 60m, 48m, "SELL", 130, "ofno-0123456789ab"), (b.GetProperty("order_type").GetString(), b.GetProperty("trigger_price").GetDecimal(),
            b.GetProperty("price").GetDecimal(), b.GetProperty("transaction_type").GetString(), b.GetProperty("quantity").GetInt32(), b.GetProperty("tag").GetString()));

        await Assert.ThrowsAsync<UpstoxOrderRefusedException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "SELL", 2, 48m, 60m), default));
        await Assert.ThrowsAsync<UpstoxOrderRefusedException>(() => kit.Orders.PlaceStopLossAsync(new("NSE:NIFTY26D2226000CE", "SELL", 2, 48m), "ofno-1", default));
    }

    [Fact]
    public async Task A_sell_is_refused_beside_an_open_stop_loss_order_for_the_same_units()
    {
        var kit = new Kit();
        kit.Upstox.On("GET", UpstoxOrderClient.OrderBookPath, HttpStatusCode.OK,
                """{"status":"success","data":[{"order_id":"1","instrument_token":"NSE_FO|1001","transaction_type":"SELL","quantity":130,"filled_quantity":0,"status":"trigger pending","tag":"ofno-1"}]}""")
            .On("GET", UpstoxApiClient.PositionsPath, HttpStatusCode.OK,
                """{"status":"success","data":[{"instrument_token":"NSE_FO|1001","trading_symbol":"NIFTY 26000 CE","product":"I","quantity":130}]}""");

        var ex = await Assert.ThrowsAsync<UpstoxOrderRefusedException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "SELL", 2, 150m), default));
        Assert.Contains("beside open SELL orders for 130", ex.Message);
        Assert.DoesNotContain(kit.Upstox.Requests, r => r.Method == "POST");
        Assert.Equal(0, kit.Orders.PlacedToday);
    }

    [Fact]
    public async Task A_lost_answer_is_an_unknown_outcome_with_its_tag_and_is_never_retried()
    {
        var kit = new Kit();
        kit.Http.FailOrders = true;
        var ex = await Assert.ThrowsAsync<UpstoxOrderUnknownException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "BUY", 1, 120m), default));
        Assert.StartsWith("ofno-", ex.Tag);
        Assert.Contains(ex.Tag, ex.Message);
        Assert.Equal(1, kit.Http.OrderAttempts);
        Assert.Equal(1, kit.Orders.PlacedToday);
    }

    [Theory]
    [InlineData(500, """{"status":"error","errors":[{"errorCode":"UDAPI100500","message":"Something went wrong"}]}""")]
    [InlineData(502, "<html><body>502 Bad Gateway</body></html>")]
    [InlineData(503, "")]
    [InlineData(504, "<html>Gateway Time-out</html>")]
    [InlineData(408, "")]
    [InlineData(200, "<html>not json</html>")]
    [InlineData(200, "")]
    [InlineData(200, """{"status":"pending"}""")]
    public async Task An_answer_that_does_not_settle_the_order_is_an_unknown_outcome(int status, string body)
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxOrderClient.PlacePath, (HttpStatusCode)status, body);
        var ex = await Assert.ThrowsAsync<UpstoxOrderUnknownException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "BUY", 1, 120m), default));
        Assert.StartsWith("ofno-", ex.Tag);
        Assert.Contains($"HTTP {status}", ex.Message);
        Assert.Equal(1, kit.Http.OrderAttempts);
    }

    [Theory]
    [InlineData(400, """{"status":"error","errors":[{"errorCode":"UDAPI1026","message":"Instrument key is required"}]}""")]
    [InlineData(200, """{"status":"error","errors":[{"errorCode":"UDAPI1052","message":"The order was not taken"}]}""")]
    [InlineData(403, "<html>blocked</html>")]
    [InlineData(429, "")]
    public async Task Upstox_saying_no_is_a_refusal_not_an_unknown_outcome(int status, string body)
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxOrderClient.PlacePath, (HttpStatusCode)status, body);
        await Assert.ThrowsAsync<UpstoxApiException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "BUY", 1, 120m), default));
        Assert.Equal(1, kit.Http.OrderAttempts);
    }

    // ------------------------------------------------- the live venue on top of it

    private static string OrderJson(string status, int filled = 0, string id = "OID1") =>
        $$"""{"order_id":"{{id}}","instrument_token":"NSE_FO|1001","transaction_type":"BUY","order_type":"LIMIT","quantity":130,"price":120,"average_price":{{(filled > 0 ? 120 : 0)}},"filled_quantity":{{filled}},"status":"{{status}}","tag":"ofno-abc"}""";

    private static string Answer(string data) => $$"""{"status":"success","data":{{data}}}""";

    private static VenueOrder Resting(params string[] ids) => new("ofno-abc", ids, "NSE:NIFTY26D2226000CE", "BUY", 130, 120m);

    private const string Cancelled = """{"status":"success","data":{"order_id":"OID1"}}""";

    [Fact]
    public async Task An_order_behind_a_gateway_error_is_found_by_its_tag_and_never_placed_again()
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxOrderClient.PlacePath, HttpStatusCode.BadGateway, "<html/>")
            .On("GET", UpstoxOrderClient.HistoryPath, HttpStatusCode.BadGateway, "<html/>")
            .On("GET", UpstoxOrderClient.HistoryPath, HttpStatusCode.OK, Answer("[]"))
            .On("GET", UpstoxOrderClient.HistoryPath, HttpStatusCode.OK, Answer($"[{OrderJson("open")}]"));

        var order = await kit.Venue.PlaceAsync("NSE:NIFTY26D2226000CE", "BUY", 2, 130, 120m, default);

        Assert.Equal(["OID1"], order.OrderIds);
        Assert.Equal(1, kit.Http.OrderAttempts);
        Assert.Contains($"tag={order.Tag}", kit.Upstox.Requests.Last().Url);
    }

    [Fact]
    public async Task An_order_never_found_stays_unknown_so_the_script_stops()
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxOrderClient.PlacePath, HttpStatusCode.GatewayTimeout, "")
            .On("GET", UpstoxOrderClient.HistoryPath, HttpStatusCode.OK, Answer("[]"));

        var ex = await Assert.ThrowsAsync<LiveOrderUnknownException>(() => kit.Venue.PlaceAsync("NSE:NIFTY26D2226000CE", "BUY", 2, 130, 120m, default));

        Assert.StartsWith("ofno-", ex.Tag);
        Assert.Equal(1, kit.Http.OrderAttempts);
        Assert.Equal(5, kit.Upstox.Requests.Count(r => r.Path == UpstoxOrderClient.HistoryPath));
    }

    [Fact]
    public async Task A_cancel_is_sent_even_when_the_order_cannot_be_read_first()
    {
        var kit = new Kit();
        kit.Http.Drop.Enqueue($"GET {UpstoxOrderClient.DetailsPath}");
        kit.Upstox.On("DELETE", UpstoxOrderClient.CancelPath, HttpStatusCode.OK, Cancelled)
            .On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.OK, Answer(OrderJson("cancelled", filled: 65)));

        var state = await kit.Venue.CancelAsync(Resting("OID1"), default);

        Assert.True(state.Final);
        Assert.Equal(65, state.FilledQuantity);
        Assert.Single(kit.Upstox.Requests, r => r.Method == "DELETE");
    }

    [Fact]
    public async Task A_slow_first_read_never_leaves_the_order_uncancelled()
    {
        var kit = new Kit(secondsPerLook: 30);
        kit.Http.Drop.Enqueue($"GET {UpstoxOrderClient.DetailsPath}");
        kit.Upstox.On("DELETE", UpstoxOrderClient.CancelPath, HttpStatusCode.OK, Cancelled)
            .On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.OK, Answer(OrderJson("cancelled")));

        Assert.True((await kit.Venue.CancelAsync(Resting("OID1"), default)).Final);
        Assert.Single(kit.Upstox.Requests, r => r.Method == "DELETE");
    }

    [Fact]
    public async Task A_cancel_that_was_lost_is_sent_again()
    {
        var kit = new Kit();
        kit.Http.Drop.Enqueue($"DELETE {UpstoxOrderClient.CancelPath}");
        kit.Upstox.On("DELETE", UpstoxOrderClient.CancelPath, HttpStatusCode.OK, Cancelled)
            .On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.OK, Answer(OrderJson("open")))
            .On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.OK, Answer(OrderJson("open")))
            .On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.OK, Answer(OrderJson("cancelled")));

        Assert.True((await kit.Venue.CancelAsync(Resting("OID1"), default)).Final);
        Assert.Single(kit.Upstox.Requests, r => r.Method == "DELETE");   // the one that got through
        Assert.Empty(kit.Http.Drop);
    }

    [Fact]
    public async Task A_cancel_that_cannot_be_read_back_says_so_instead_of_throwing()
    {
        var kit = new Kit();
        kit.Upstox.On("DELETE", UpstoxOrderClient.CancelPath, HttpStatusCode.OK, Cancelled)
            .On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.OK, Answer(OrderJson("open", filled: 65)))
            .On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.ServiceUnavailable, "");

        var state = await kit.Venue.CancelAsync(Resting("OID1"), default);

        Assert.False(state.Final);
        Assert.Equal(65, state.FilledQuantity);                          // the last thing known
        Assert.Contains("could not be read back", state.Status);
        Assert.Single(kit.Upstox.Requests, r => r.Method == "DELETE");   // accepted once, not sent again
    }

    [Fact]
    public async Task An_order_known_only_by_its_tag_is_cancelled_by_the_id_found()
    {
        var kit = new Kit();
        kit.Upstox.On("DELETE", UpstoxOrderClient.CancelPath, HttpStatusCode.OK, Cancelled)
            .On("GET", UpstoxOrderClient.HistoryPath, HttpStatusCode.OK, Answer($"[{OrderJson("open")}]"))
            .On("GET", UpstoxOrderClient.HistoryPath, HttpStatusCode.OK, Answer($"[{OrderJson("cancelled")}]"));

        Assert.True((await kit.Venue.CancelAsync(Resting(), default)).Final);
        Assert.Contains("order_id=OID1", Assert.Single(kit.Upstox.Requests, r => r.Method == "DELETE").Url);
    }

    [Fact]
    public async Task An_order_in_two_parts_is_not_final_while_one_is_unread()
    {
        var kit = new Kit();
        kit.Upstox.On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.OK, Answer(OrderJson("complete", filled: 65)))
            .On("GET", UpstoxOrderClient.DetailsPath, HttpStatusCode.OK, Answer("null"));
        Assert.False((await kit.Venue.ReadAsync(Resting("OID1", "OID2"), default)).Final);
    }

    [Fact]
    public async Task A_static_ip_refusal_says_so()
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxOrderClient.PlacePath, HttpStatusCode.Forbidden,
            """{"status":"error","errors":[{"errorCode":"UDAPI1154","message":"Request blocked due to static IP restriction"}]}""");
        var ex = await Assert.ThrowsAsync<UpstoxApiException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "BUY", 1, 120m), default));
        Assert.Equal("UDAPI1154", ex.ErrorCode);
        Assert.Contains("static IP", ex.Message);
        Assert.False(ex.IsAuthFailure);
    }

    [Fact]
    public async Task The_days_count_stops_orders_before_upstox_does()
    {
        var kit = new Kit(maxPerDay: 1);
        kit.Upstox.On("POST", UpstoxOrderClient.PlacePath, HttpStatusCode.OK, Placed);
        await kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "BUY", 1, 120m), default);
        await Assert.ThrowsAsync<UpstoxOrderRefusedException>(() => kit.Orders.PlaceLimitAsync(new("NSE:NIFTY26D2226000CE", "BUY", 1, 120m), default));
        Assert.Single(kit.Upstox.Requests);
    }

    [Fact]
    public async Task A_cancel_goes_to_the_order_host_even_with_orders_off()
    {
        var kit = new Kit(enabled: false);
        kit.Upstox.On("DELETE", UpstoxOrderClient.CancelPath, HttpStatusCode.OK,
            """{"status":"success","data":{"order_id":"240108010918222"},"metadata":{"latency":40}}""");

        Assert.Equal("240108010918222", await kit.Orders.CancelAsync("240108010918222", default));
        Assert.Equal("https://api-hft.upstox.com/v3/order/cancel?order_id=240108010918222", Assert.Single(kit.Upstox.Requests).Url);
        await Assert.ThrowsAsync<UpstoxOrderRefusedException>(() => kit.Orders.CancelAsync("1;DROP", default));
    }

    [Fact]
    public async Task The_order_book_is_read_as_a_bare_array_or_under_data()
    {
        const string order = """{"order_id":"231019025564880","exchange_order_id":"1300000025660919","instrument_token":"NSE_FO|1001","trading_symbol":"NIFTY 26000 CE","transaction_type":"BUY","order_type":"LIMIT","product":"I","quantity":65,"price":120.05,"average_price":0,"filled_quantity":0,"pending_quantity":65,"status":"open","status_message":null,"tag":"ofno-abc","order_timestamp":"2026-12-21 10:01:02"}""";
        var kit = new Kit();
        kit.Upstox.On("GET", UpstoxOrderClient.OrderBookPath, HttpStatusCode.OK, $"[{order}]")
            .On("GET", UpstoxOrderClient.OrderBookPath, HttpStatusCode.OK, $$"""{"status":"success","data":[{{order}}]}""");

        var bare = Assert.Single(await kit.Orders.GetOrderBookAsync(default));
        var wrapped = Assert.Single(await kit.Orders.GetOrderBookAsync(default));
        Assert.Equal(bare, wrapped);
        Assert.Equal("open", bare.Status);
        Assert.False(bare.IsFinal);
        Assert.Equal(65m, bare.PendingQuantity);
        Assert.Equal("https://api.upstox.com/v2/order/retrieve-all", kit.Upstox.Requests[0].Url);
    }

    [Fact]
    public void The_order_client_sends_no_market_order_of_any_kind()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "AlgoTrading.Infrastructure", "Providers", "Upstox", "UpstoxOrderClient.cs"));
        Assert.Contains("[\"order_type\"] = request.Trigger is null ? \"LIMIT\" : \"SL\"", source);
        Assert.DoesNotContain("\"MARKET\"", source);
        Assert.DoesNotContain("\"SL-M\"", source);
    }

    // ------------------------------------------------------------- fixtures

    private static long ExpiryMs(int day) => new DateTimeOffset(2026, 12, day, 23, 59, 59, Ist).ToUnixTimeMilliseconds();

    private static string Option(string key, string underlying, int day, int strike, string type, bool weekly, string segment = "NSE_FO") =>
        $$"""{"weekly":{{(weekly ? "true" : "false")}},"segment":"{{segment}}","name":"{{underlying}}","exchange":"NSE","expiry":{{ExpiryMs(day)}},"instrument_type":"{{type}}","asset_symbol":"{{underlying}}","underlying_symbol":"{{underlying}}","instrument_key":"{{key}}","lot_size":65,"freeze_quantity":1755.0,"exchange_token":"1","minimum_lot":65,"tick_size":5.0,"trading_symbol":"{{underlying}} {{strike.ToString(CultureInfo.InvariantCulture)}} {{type}}","strike_price":{{strike.ToString(CultureInfo.InvariantCulture)}}.0}""";

    private static UpstoxInstrument Instrument(string key, string underlying, int day, int strike, string type, bool weekly, string segment = "NSE_FO") =>
        new(key, $"{underlying} {strike} {type}", segment, underlying, new DateOnly(2026, 12, day), strike, type, 65, 0.05m, 1755, weekly);

    private static byte[] Gz(string json)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(Encoding.UTF8.GetBytes(json));
        return ms.ToArray();
    }

    /// <param name="secondsPerLook">How far the stopwatch moves each time it is read: a slow broker.</param>
    private sealed class Clock(DateTimeOffset now, int secondsPerLook = 0) : TimeProvider
    {
        private long _seconds;

        public override DateTimeOffset GetUtcNow() => now;

        public override long TimestampFrequency => 1;

        public override long GetTimestamp() => _seconds += secondsPerLook;

        /// <summary>Every wait is over at once.</summary>
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }

    /// <summary>Upstox's instrument files from memory; every other call to the fake broker.</summary>
    private sealed class Routes(FakeBroker upstox, byte[] nse, byte[] bse) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _upstox = new(upstox, disposeHandler: false);
        public int InstrumentReads;
        public int OrderAttempts;
        public bool FailOrders;

        /// <summary>The next calls that lose their connection, as "METHOD /path", in order.</summary>
        public readonly Queue<string> Drop = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "assets.upstox.com")
            {
                InstrumentReads++;
                var bytes = uri.AbsolutePath.EndsWith("BSE.json.gz", StringComparison.Ordinal) ? bse : nse;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }
            if (uri.AbsolutePath == UpstoxOrderClient.PlacePath)
            {
                OrderAttempts++;
                if (FailOrders) throw new HttpRequestException("connection reset");
            }
            if (Drop.TryPeek(out var lost) && lost == $"{request.Method.Method} {uri.AbsolutePath}")
            {
                Drop.Dequeue();
                throw new HttpRequestException("connection reset");
            }
            return _upstox.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The order client over a fake Upstox, signed in at 09:00 IST on 21 Dec 2026 and asked at 10:00.</summary>
    private sealed class Kit
    {
        public readonly FakeBroker Upstox = new();
        public readonly Routes Http;
        public readonly UpstoxOrderClient Orders;
        public readonly UpstoxVenue Venue;

        public Kit(bool enabled = true, string algoName = "", int maxPerDay = 40, int secondsPerLook = 0)
        {
            var time = new Clock(new DateTimeOffset(2026, 12, 21, 10, 0, 0, Ist), secondsPerLook);
            var settings = new Monitor<UpstoxSettings>(new UpstoxSettings
            {
                Orders = new UpstoxOrderSettings { Enabled = enabled, AlgoName = algoName, MaxOrdersPerDay = maxPerDay },
            });
            string nse = "[" + string.Join(",",
                Option("NSE_FO|1001", "NIFTY", 22, 26000, "CE", weekly: true),
                Option("NSE_FO|1002", "NIFTY", 29, 26000, "CE", weekly: false)) + "]";
            Http = new Routes(Upstox, Gz(nse), Gz("[]"));
            var factory = new Factory(Http);

            var session = new BrokerSession
            {
                ProviderKey = "upstox",
                BrokerName = "UPSTOX",
                AccessToken = "fixture-upstox-access",
                UpdatedUtc = new DateTimeOffset(2026, 12, 21, 9, 0, 0, Ist).UtcDateTime,
            };
            var sessions = BrokerOAuthTests.Stub<IBrokerSessionStore>.Create((name, args) => name switch
            {
                "GetForProviderAsync" => Task.FromResult<BrokerSession?>(session),
                "MarkTokenRefusedAsync" => Task.FromResult(true),
                _ => throw new NotSupportedException(name),
            });

            var account = new UpstoxApiClient(factory, sessions, settings, NullLogger<UpstoxApiClient>.Instance, time);
            var instruments = new UpstoxInstruments(factory, settings, NullLogger<UpstoxInstruments>.Instance, time);
            Orders = new UpstoxOrderClient(factory, sessions, settings, account, instruments, new UpstoxOrderCounter(time), NullLogger<UpstoxOrderClient>.Instance);

            var services = new ServiceCollection().AddScoped(_ => Orders).BuildServiceProvider();
            Venue = new UpstoxVenue(services.GetRequiredService<IServiceScopeFactory>(), time);
        }
    }
}
