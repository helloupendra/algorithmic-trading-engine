using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Services;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Providers;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers;
using AlgoTrading.Infrastructure.Providers.Upstox;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static AlgoTrading.UnitTests.PortfolioTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The Upstox connector, part one: the daily sign-in, bound to the browser that
/// pressed Connect, and a read-only view of the account. Every Upstox answer here
/// is made up in Upstox's documented shape; no test reaches a network.
/// </summary>
public class UpstoxConnectorTests
{
    private const string ApiKey = "fixture-api-key-0001";
    private const string ApiSecret = "fixture-secret-9f8e7d";
    private const string Redirect = "https://openfno.test/api/upstox/callback";

    private static DateTime Ist(int day, int hour, int minute) =>
        new DateTime(2026, 12, day, hour, minute, 0, DateTimeKind.Utc).AddMinutes(-330);

    // ------------------------------------------------------------ token life

    [Theory]
    [InlineData(21, 9, 0, 22)]   // morning sign-in: ends 03:30 the next day
    [InlineData(21, 23, 59, 22)] // late night: still the next morning
    [InlineData(22, 2, 0, 22)]   // after midnight: ends at 03:30 the same night
    [InlineData(22, 3, 30, 23)]  // at 03:30 exactly: a new day's token
    public void A_token_ends_at_the_next_0330_IST(int day, int hour, int minute, int endDay)
    {
        var expires = BrokerSession.TokenExpiryUtc("upstox", "UPSTOX", Ist(day, hour, minute));
        Assert.Equal(Ist(endDay, 3, 30), expires);
    }

    [Fact]
    public void A_connected_session_reads_as_signed_out_from_0330()
    {
        var session = new BrokerSession { ProviderKey = "upstox", AccessToken = "t", UpdatedUtc = Ist(21, 9, 0) };
        Assert.True(session.IsAuthenticatedAt(Ist(22, 3, 29)));
        Assert.False(session.IsAuthenticatedAt(Ist(22, 3, 30)));
        Assert.True(ProvidersController.IsReconnectDue(ProviderAuthKind.OAuthDaily, session.UpdatedUtc, session.ExpiresAtUtc, Ist(22, 3, 30)));
    }

    [Fact]
    public void The_FYERS_rule_is_unchanged()
    {
        Assert.Equal(Ist(22, 6, 0), BrokerSession.TokenExpiryUtc("fyers", null, Ist(21, 9, 0)));
        Assert.Equal(Ist(21, 6, 0), BrokerSession.TokenExpiryUtc("fyers", null, Ist(21, 5, 59)));
    }

    // -------------------------------------------------------------- sign-in

    [Fact]
    public void The_dialog_url_carries_the_key_the_redirect_and_the_state()
    {
        string url = UpstoxLoginFlow.DialogUrl("https://api.upstox.com/", "key with space", Redirect, "desk-abc");
        Assert.StartsWith("https://api.upstox.com/v2/login/authorization/dialog?response_type=code&", url);
        Assert.Contains("client_id=key%20with%20space", url);
        Assert.Contains("redirect_uri=https%3A%2F%2Fopenfno.test%2Fapi%2Fupstox%2Fcallback", url);
        Assert.EndsWith("&state=desk-abc", url);
    }

    [Fact]
    public async Task Connect_without_the_app_credentials_says_what_is_missing()
    {
        var kit = new Kit(withCredentials: false);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Login.GetLoginUrlAsync("desk-x"));
        Assert.Contains("UPSTOX_API_KEY", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Login.GetLoginUrlAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_code_is_exchanged_once_and_saved_as_the_upstox_session()
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxLoginFlow.TokenPath, HttpStatusCode.OK, TokenAnswer("AB1234"));

        var signIn = await kit.Login.CompleteAsync("code-1");

        var seen = Assert.Single(kit.Upstox.Requests);
        Assert.Equal("https://api.upstox.com/v2/login/authorization/token", seen.Url);
        var form = Form(seen.Body!);
        Assert.Equal("code-1", form["code"]);
        Assert.Equal(ApiKey, form["client_id"]);
        Assert.Equal(ApiSecret, form["client_secret"]);
        Assert.Equal(Redirect, form["redirect_uri"]);
        Assert.Equal("authorization_code", form["grant_type"]);

        var saved = Assert.Single(kit.Saved);
        Assert.Equal("upstox", saved.ProviderKey);
        Assert.Equal("UPSTOX", saved.BrokerName);
        Assert.Equal("fixture-upstox-access", saved.AccessToken);
        Assert.Equal(string.Empty, saved.RefreshToken);
        Assert.Equal("••••34", signIn.UserId);
    }

    [Fact]
    public async Task A_token_answer_wrapped_in_data_is_read_too()
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxLoginFlow.TokenPath, HttpStatusCode.OK,
            """{"status":"success","data":{"user_id":"AB1234","access_token":"fixture-upstox-access"}}""");
        await kit.Login.CompleteAsync("code-1");
        Assert.Equal("fixture-upstox-access", Assert.Single(kit.Saved).AccessToken);
    }

    [Fact]
    public async Task A_refused_exchange_names_upstox_code_never_the_secret_and_saves_nothing()
    {
        var kit = new Kit();
        kit.Upstox.On("POST", UpstoxLoginFlow.TokenPath, HttpStatusCode.BadRequest,
            $$"""{"status":"error","errors":[{"errorCode":"UDAPI100069","message":"Check your 'client_secret' {{ApiSecret}}","propertyPath":null,"invalidValue":null}]}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Login.CompleteAsync("code-1"));
        Assert.Contains("UDAPI100069", ex.Message);
        Assert.DoesNotContain(ApiSecret, ex.Message);
        Assert.Empty(kit.Saved);
    }

    [Fact]
    public async Task A_missing_code_is_refused_without_a_call()
    {
        var kit = new Kit();
        await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Login.CompleteAsync(" "));
        Assert.Empty(kit.Upstox.Requests);
        Assert.Empty(kit.Saved);
    }

    [Fact]
    public async Task A_sign_in_to_another_account_is_refused_when_the_user_is_pinned()
    {
        var kit = new Kit(pinnedUser: "ZZ9999");
        kit.Upstox.On("POST", UpstoxLoginFlow.TokenPath, HttpStatusCode.OK, TokenAnswer("AB1234"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Login.CompleteAsync("code-1"));
        Assert.Contains("Nothing was saved", ex.Message);
        Assert.DoesNotContain("AB1234", ex.Message);
        Assert.Empty(kit.Saved);
    }

    // ------------------------------------------------ callback and the state

    [Fact]
    public async Task Connect_binds_a_state_to_the_browser_and_the_callback_saves_once()
    {
        using var desk = new Desk();
        desk.Kit.Upstox.On("POST", UpstoxLoginFlow.TokenPath, HttpStatusCode.OK, TokenAnswer("AB1234"));

        var (state, cookie, url) = await desk.ConnectAsync();
        Assert.StartsWith("https://api.upstox.com/v2/login/authorization/dialog?", url);
        Assert.StartsWith("desk-", state);

        var first = Assert.IsType<RedirectResult>(await desk.Callback(cookie).Callback("code-1", state, default));
        Assert.Equal("/system/connectors/upstox?connected=1", first.Url);
        Assert.Single(desk.Kit.Saved);

        // The same redirect again (a refresh, a replay): refused, nothing exchanged.
        var again = Assert.IsType<RedirectResult>(await desk.Callback(cookie).Callback("code-1", state, default));
        Assert.StartsWith("/system/connectors/upstox?connected=0&reason=", again.Url);
        Assert.Single(desk.Kit.Upstox.Requests);
        Assert.Single(desk.Kit.Saved);
    }

    [Theory]
    [InlineData("missing-state")]
    [InlineData("unknown-state")]
    [InlineData("missing-cookie")]
    [InlineData("wrong-cookie")]
    [InlineData("other-connector")]
    public async Task A_callback_that_is_not_this_browsers_upstox_sign_in_exchanges_nothing(string kind)
    {
        using var desk = new Desk();
        desk.Kit.Upstox.On("POST", UpstoxLoginFlow.TokenPath, HttpStatusCode.OK, TokenAnswer("AB1234"));
        var (state, cookie, _) = await desk.ConnectAsync(kind == "other-connector" ? "fyers" : "upstox");
        if (kind == "missing-state") state = null!;
        if (kind == "unknown-state") state = "desk-" + new string('0', 64);
        if (kind == "missing-cookie") cookie = null!;
        if (kind == "wrong-cookie") cookie = new string('0', 64);

        var result = Assert.IsType<RedirectResult>(await desk.Callback(cookie).Callback("code-1", state, default));
        Assert.StartsWith("/system/connectors/upstox?connected=0&reason=", result.Url);
        Assert.Empty(desk.Kit.Upstox.Requests);
        Assert.Empty(desk.Kit.Saved);
    }

    // ------------------------------------------------------ the account, read

    [Fact]
    public async Task The_account_is_read_with_the_days_token()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(21, 9, 0));
        kit.Upstox.Get(UpstoxApiClient.ProfilePath, ProfileAnswer)
            .Get(UpstoxApiClient.FundsPath, FundsAnswer)
            .Get(UpstoxApiClient.PositionsPath, PositionsAnswer)
            .Get(UpstoxApiClient.HoldingsPath, HoldingsAnswer);

        var account = await kit.Api.ReadAccountAsync(default);

        Assert.All(kit.Upstox.Requests, r =>
        {
            Assert.Equal("GET", r.Method);
            Assert.Equal("Bearer fixture-upstox-access", r.Headers["Authorization"]);
        });
        Assert.Equal(4, kit.Upstox.Requests.Count);

        Assert.Equal("••••34", account.Profile.UserId);
        Assert.True(account.Profile.IsActive);
        Assert.Contains("NFO", account.Profile.Exchanges);
        Assert.Equal(125000.5m, account.Funds!.AvailableMargin);
        Assert.Equal(4321.25m, account.Funds.UsedMargin);
        Assert.Null(account.FundsNote);

        var p = Assert.Single(account.Positions);
        Assert.Equal("NSE_FO|52618", p.InstrumentToken);
        Assert.Equal("NIFTY26DEC26000CE", p.TradingSymbol);
        Assert.Equal(130m, p.Quantity);
        Assert.Equal(1m, p.Multiplier);
        Assert.Equal(1950m, p.Pnl);

        var h = Assert.Single(account.Holdings);
        Assert.Equal("NIFTYBEES", h.TradingSymbol);
        Assert.Equal("INF204KB14I2", h.Isin);
        Assert.Equal(10m, h.Quantity);
    }

    [Fact]
    public async Task Funds_in_their_night_window_leave_the_positions_readable()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(21, 9, 0));
        kit.Upstox.Get(UpstoxApiClient.ProfilePath, ProfileAnswer)
            .On("GET", UpstoxApiClient.FundsPath, HttpStatusCode.BadRequest,
                """{"status":"error","errors":[{"errorCode":"UDAPI100072","message":"The Funds service is accessible from 5:30 AM to 12:00 AM IST daily"}]}""")
            .Get(UpstoxApiClient.PositionsPath, PositionsAnswer)
            .Get(UpstoxApiClient.HoldingsPath, """{"status":"success","data":[]}""");

        var account = await kit.Api.ReadAccountAsync(default);

        Assert.Null(account.Funds);
        Assert.Contains("05:30", account.FundsNote);
        Assert.Single(account.Positions);
        Assert.Empty(account.Holdings);
    }

    [Fact]
    public async Task A_refused_token_is_blanked_and_reported_as_a_sign_in_problem()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(21, 9, 0));
        kit.Upstox.On("GET", UpstoxApiClient.ProfilePath, HttpStatusCode.Unauthorized,
            """{"status":"error","errors":[{"errorCode":"UDAPI100050","message":"Invalid token used to access API"}]}""");

        var ex = await Assert.ThrowsAsync<UpstoxApiException>(() => kit.Api.ProfileAsync(default));
        Assert.True(ex.IsAuthFailure);
        Assert.Equal("UDAPI100050", ex.ErrorCode);
        Assert.Equal(["fixture-upstox-access"], kit.Refused);
        Assert.DoesNotContain("fixture-upstox-access", ex.Message);
    }

    [Fact]
    public async Task Not_signed_in_today_makes_no_call()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(20, 9, 0)); // ended 21 Dec 03:30
        var ex = await Assert.ThrowsAsync<UpstoxApiException>(() => kit.Api.ReadAccountAsync(default));
        Assert.True(ex.IsAuthFailure);
        Assert.Empty(kit.Upstox.Requests);
    }

    [Fact]
    public void Parsers_tolerate_missing_and_string_typed_fields()
    {
        using var doc = JsonDocument.Parse(
            """{"status":"success","data":[{"tradingsymbol":"SBIN","instrument_token":"NSE_EQ|INE062A01020","quantity":"5","average_price":"801.10","exchange":"NSE"},{"foo":1}]}""");
        var h = Assert.Single(UpstoxApiClient.Holdings(UpstoxApiClient.Data(doc.RootElement)));
        Assert.Equal("SBIN", h.TradingSymbol);
        Assert.Equal(5m, h.Quantity);
        Assert.Equal(801.10m, h.AveragePrice);
        Assert.Null(h.LastPrice);
        Assert.Null(UpstoxApiClient.Funds(default));
        Assert.Empty(UpstoxApiClient.Positions(default));
    }

    // -------------------------------------------- read only, and registered

    /// <summary>The order and trade-management calls of Upstox's API, and the words for them.</summary>
    private static readonly Regex OrderLike = new(
        @"/order|order/|/orders|placeorder|modifyorder|cancelorder|/trades|/gtt|convert|exit|/charges/|/margin|HttpMethod\.(Post|Put|Patch|Delete)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void The_account_client_names_no_order_call_and_only_reads()
    {
        string file = Path.Combine(RepoRoot(), "src", "AlgoTrading.Infrastructure", "Providers", "Upstox", "UpstoxApiClient.cs");
        var offenders = File.ReadLines(file)
            .Select((line, i) => (line, i))
            .Where(x => OrderLike.IsMatch(x.line))
            .Select(x => $"{x.i + 1}: {x.line.Trim()}")
            .ToList();
        Assert.True(offenders.Count == 0, "order-like calls in UpstoxApiClient:\n  " + string.Join("\n  ", offenders));

        var paths = typeof(UpstoxApiClient).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f is { IsLiteral: true } && f.Name.EndsWith("Path", StringComparison.Ordinal))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Order()
            .ToList();
        Assert.Equal(
            ["/v2/market-quote/quotes", "/v2/portfolio/long-term-holdings", "/v2/portfolio/short-term-positions", "/v2/user/get-funds-and-margin", "/v2/user/profile"],
            paths);
    }

    [Fact]
    public void Only_the_order_client_names_an_order_path()
    {
        var dir = Path.Combine(RepoRoot(), "src", "AlgoTrading.Infrastructure", "Providers", "Upstox");
        var words = new Regex(@"/v\d/order|place[-_]?order|PlaceOrder|order/place", RegexOptions.IgnoreCase);
        var offenders = Directory.GetFiles(dir, "*.cs")
            .Where(f => Path.GetFileName(f) != "UpstoxOrderClient.cs")
            .SelectMany(f => File.ReadLines(f).Select((l, i) => (f, l, i)))
            .Where(x => words.IsMatch(x.l))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}")
            .ToList();
        Assert.Empty(offenders);
        Assert.False(UpstoxProvider.Descriptor.Capabilities.Orders);
    }

    [Fact]
    public void The_connector_registers_with_its_callback_and_env_credentials()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["UPSTOX_API_KEY"] = ApiKey,
            ["UPSTOX_API_SECRET"] = ApiSecret,
            ["UPSTOX_USER_ID"] = "AB1234",
        }).Build();
        var services = new ServiceCollection();
        var seed = new ProviderCatalogSeed();
        var fallbacks = new ProviderCredentialFallbacks();
        services.AddUpstoxProvider(config, seed, fallbacks);

        var descriptor = Assert.Single(seed.Descriptors, d => d.Key == "upstox");
        Assert.Equal("/api/upstox/callback", descriptor.CallbackPath);
        Assert.Equal(ProviderAuthKind.OAuthDaily, descriptor.Auth);
        Assert.False(descriptor.Capabilities.History);

        var creds = fallbacks.Find("upstox");
        Assert.Equal("config", creds.Source);
        Assert.Equal(ApiKey, creds.ClientId);
        Assert.Equal(ApiSecret, creds.SecretKey);
        Assert.Equal("https://openfno.com/api/upstox/callback", creds.RedirectUri);

        using var provider = services.AddLogging().BuildServiceProvider();
        Assert.Equal("AB1234", provider.GetRequiredService<IOptionsMonitor<UpstoxSettings>>().CurrentValue.UserId);
    }

    // ------------------------------------------------------------- Test API and a pasted token

    private const string PastedToken = "eyJpasted.fixture-token.0001";

    [Fact]
    public async Task The_test_reads_the_whole_profile_with_the_id_and_email_masked()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(21, 9, 0));
        kit.Upstox.Get(UpstoxApiClient.ProfilePath, ProfileAnswer).Get(UpstoxApiClient.QuotesPath, QuotesAnswer);

        var report = await UpstoxSelfTest.RunAsync(kit.Login, kit.Api, kit.Time, CancellationToken.None);

        Assert.True(report.Ok);
        Assert.Equal([UpstoxSelfTest.AppStep, UpstoxSelfTest.TokenStep, UpstoxSelfTest.ProfileStep, UpstoxSelfTest.PriceStep], report.Steps.Select(s => s.Step));
        Assert.Contains("NIFTY 25310.55", report.Steps[^1].Detail);
        Assert.All(report.Steps, s => Assert.True(s.Ok, s.Detail));
        Assert.Contains(Redirect, report.Steps[0].Detail);
        var p = report.Profile!;
        Assert.Equal("Test User", p.UserName);
        Assert.Equal("••••34", p.UserId);
        Assert.Equal("so•••@example.test", p.Email);
        Assert.Equal("UPSTOX", p.Broker);
        Assert.True(p.IsActive);
        Assert.True(p.Poa);
        Assert.Null(p.Ddpi); // the fixture does not say
        Assert.Equal(["NSE", "NFO", "BSE"], p.Exchanges);
        Assert.Equal(new DateTime(2026, 12, 21, 22, 0, 0, DateTimeKind.Utc), report.ExpiresUtc); // 03:30 IST on the 22nd
        Assert.Equal(2, kit.Upstox.Requests.Count);
        Assert.All(kit.Upstox.Requests, seen => Assert.Equal("Bearer fixture-upstox-access", seen.Headers["Authorization"]));

        // The answer never holds the real id or email.
        string json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("AB1234", json);
        Assert.DoesNotContain("someone@", json);
    }

    [Fact]
    public async Task The_test_still_passes_without_a_price_and_says_there_is_no_backup()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(21, 9, 0));
        kit.Upstox.Get(UpstoxApiClient.ProfilePath, ProfileAnswer).On("GET", UpstoxApiClient.QuotesPath, HttpStatusCode.TooManyRequests,
            """{"status":"error","errors":[{"errorCode":"UDAPI10005","message":"Too Many Request Sent"}]}""");

        var report = await UpstoxSelfTest.RunAsync(kit.Login, kit.Api, kit.Time, CancellationToken.None);

        Assert.True(report.Ok);
        Assert.False(report.Steps[^1].Ok);
        Assert.Contains("No backup price", report.Steps[^1].Detail);
        Assert.Empty(kit.Refused);
    }

    // The shape of Upstox's documented answer ("Full market quotes"), an index and an option.
    private const string QuotesAnswer = """
        {"status":"success","data":{
          "NSE_INDEX:Nifty 50":{"ohlc":{"open":25200.1,"high":25340.0,"low":25180.0,"close":25190.4},
            "depth":{"buy":[],"sell":[]},"timestamp":"2026-12-21T10:00:00.000+05:30","instrument_token":"NSE_INDEX|Nifty 50",
            "symbol":"NA","last_price":25310.55,"volume":null,"oi":null},
          "NSE_FO:NIFTY26DEC25300CE":{"ohlc":{"open":120.0,"high":150.0,"low":95.0,"close":118.0},
            "depth":{"buy":[{"quantity":130,"price":101.2,"orders":2},{"quantity":65,"price":101.1,"orders":1}],
                     "sell":[{"quantity":0,"price":0.0,"orders":0}]},
            "timestamp":"2026-12-21T10:00:00.000+05:30","instrument_token":"NSE_FO|45678","symbol":"NIFTY26DEC25300CE",
            "last_price":101.35,"volume":1234500,"oi":900.0},
          "NSE_FO:UNTRADED":{"instrument_token":"NSE_FO|99999","last_price":0.0}}}
        """;

    [Fact]
    public async Task Prices_come_back_by_the_key_they_were_asked_with_in_one_call()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(21, 9, 0));
        kit.Upstox.Get(UpstoxApiClient.QuotesPath, QuotesAnswer);

        var quotes = await kit.Api.QuotesAsync(["NSE_INDEX|Nifty 50", "NSE_FO|45678", "NSE_FO|99999"], CancellationToken.None);

        Assert.Equal(new UpstoxQuote("NSE_INDEX|Nifty 50", 25310.55m, null, null, null, null, null), quotes["NSE_INDEX|Nifty 50"]);
        Assert.Equal(new UpstoxQuote("NSE_FO|45678", 101.35m, 101.2m, 130, null, null, 1234500), quotes["NSE_FO|45678"]);
        Assert.Equal(2, quotes.Count); // never traded: a zero is no price
        var seen = Assert.Single(kit.Upstox.Requests);
        Assert.Contains("instrument_key=NSE_INDEX%7CNifty%2050,NSE_FO%7C45678,NSE_FO%7C99999", new Uri(seen.Url).AbsoluteUri);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => kit.Api.QuotesAsync([], CancellationToken.None));
    }

    [Fact]
    public async Task The_test_with_no_token_says_connect_or_paste_and_calls_nothing()
    {
        var kit = new Kit();

        var report = await UpstoxSelfTest.RunAsync(kit.Login, kit.Api, kit.Time, CancellationToken.None);

        Assert.False(report.Ok);
        Assert.Equal(2, report.Steps.Count);
        Assert.True(report.Steps[0].Ok);
        Assert.False(report.Steps[1].Ok);
        Assert.Contains("paste", report.Steps[1].Detail);
        Assert.Null(report.Profile);
        Assert.Empty(kit.Upstox.Requests);
    }

    [Fact]
    public async Task The_test_names_a_missing_key_and_still_reads_the_profile_of_a_pasted_token()
    {
        var kit = new Kit(withCredentials: false);
        kit.SignedIn(PastedToken, Ist(21, 9, 0));
        kit.Upstox.Get(UpstoxApiClient.ProfilePath, ProfileAnswer);

        var report = await UpstoxSelfTest.RunAsync(kit.Login, kit.Api, kit.Time, CancellationToken.None);

        Assert.False(report.Steps[0].Ok);
        Assert.Contains("key and secret", report.Steps[0].Detail);
        Assert.True(report.Ok);
        Assert.Equal("Test User", report.Profile!.UserName);
    }

    [Fact]
    public async Task The_test_shows_a_refused_token_and_the_session_is_blanked()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(21, 9, 0));
        kit.Upstox.On("GET", UpstoxApiClient.ProfilePath, HttpStatusCode.Unauthorized,
            """{"status":"error","errors":[{"errorCode":"UDAPI100050","message":"Invalid token used to access API"}]}""");

        var report = await UpstoxSelfTest.RunAsync(kit.Login, kit.Api, kit.Time, CancellationToken.None);

        Assert.False(report.Ok);
        Assert.False(report.Steps[^1].Ok);
        Assert.Contains("Press Connect", report.Steps[^1].Detail);
        Assert.Equal(["fixture-upstox-access"], kit.Refused);
    }

    [Fact]
    public async Task A_pasted_token_is_asked_of_upstox_and_then_saved_as_the_session()
    {
        var kit = new Kit();
        kit.Upstox.Get(UpstoxApiClient.ProfilePath, ProfileAnswer);

        var check = await kit.Api.CheckTokenAsync(PastedToken, CancellationToken.None);
        Assert.Empty(kit.Saved); // asking saves nothing
        var signIn = await kit.Login.SaveCheckedTokenAsync(PastedToken, check.UserId);

        Assert.Equal("Bearer " + PastedToken, Assert.Single(kit.Upstox.Requests).Headers["Authorization"]);
        Assert.Equal("AB1234", check.UserId);
        Assert.Equal("Test User", check.Profile.UserName);
        var saved = Assert.Single(kit.Saved);
        Assert.Equal("upstox", saved.ProviderKey);
        Assert.Equal("UPSTOX", saved.BrokerName);
        Assert.Equal(PastedToken, saved.AccessToken);
        Assert.Equal("••••34", signIn.UserId);
        Assert.Equal(new DateTime(2026, 12, 21, 22, 0, 0, DateTimeKind.Utc), signIn.ExpiresUtc);
    }

    [Fact]
    public async Task A_pasted_token_upstox_refuses_saves_nothing_and_leaves_the_session_alone()
    {
        var kit = new Kit();
        kit.SignedIn("fixture-upstox-access", Ist(21, 9, 0));
        kit.Upstox.On("GET", UpstoxApiClient.ProfilePath, HttpStatusCode.Unauthorized,
            """{"status":"error","errors":[{"errorCode":"UDAPI100050","message":"Invalid token used to access API"}]}""");

        var ex = await Assert.ThrowsAsync<UpstoxApiException>(() => kit.Api.CheckTokenAsync(PastedToken, CancellationToken.None));

        Assert.True(ex.IsAuthFailure);
        Assert.Contains("does not accept this token", ex.Message);
        Assert.DoesNotContain(PastedToken, ex.Message);
        Assert.Empty(kit.Refused); // the saved session is not this token's to blank
        Assert.Empty(kit.Saved);
    }

    [Fact]
    public async Task A_pasted_token_of_another_account_is_refused_by_the_pin()
    {
        var kit = new Kit(pinnedUser: "ZZ9999");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Login.SaveCheckedTokenAsync(PastedToken, "AB1234"));

        Assert.Contains("Nothing was saved", ex.Message);
        Assert.Contains("••••34", ex.Message);
        Assert.DoesNotContain("AB1234", ex.Message);
        Assert.Empty(kit.Saved);
    }

    [Theory]
    [InlineData("eyJpasted.fixture-token.0001", "eyJpasted.fixture-token.0001")]
    [InlineData("  Bearer eyJpasted.fixture-token.0001 \n", "eyJpasted.fixture-token.0001")]
    [InlineData("eyJpasted fixture-token.0001", null)] // a space inside
    [InlineData("eyJpasted.fixture-\ntoken.0001", null)] // a line break inside
    [InlineData("short", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_pasted_token_is_cleaned_or_refused(string? pasted, string? expected) =>
        Assert.Equal(expected, UpstoxLoginFlow.CleanToken(pasted));

    [Theory]
    [InlineData("someone@example.test", "so•••@example.test")]
    [InlineData("a@b.in", "a•••@b.in")]
    [InlineData("no-at-sign", "•••")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void An_email_is_masked_to_two_letters(string? email, string expected) =>
        Assert.Equal(expected, UpstoxApiClient.MaskEmail(email));

    [Fact]
    public void Ddpi_is_read_when_upstox_says_it()
    {
        using var doc = JsonDocument.Parse("""{"user_id":"AB1234","ddpi":true,"poa":false}""");
        var card = UpstoxApiClient.ProfileCard(doc.RootElement);
        Assert.True(card.Ddpi);
        Assert.False(card.Poa);
    }

    // ------------------------------------------------------------- fixtures

    private static string TokenAnswer(string userId) =>
        $$"""{"email":"someone@example.test","exchanges":["NSE","NFO"],"products":["D","I"],"broker":"UPSTOX","user_id":"{{userId}}","user_name":"Test User","order_types":["MARKET","LIMIT"],"user_type":"individual","poa":false,"is_active":true,"access_token":"fixture-upstox-access","extended_token":null}""";

    private const string ProfileAnswer =
        """{"status":"success","data":{"email":"someone@example.test","exchanges":["NSE","NFO","BSE"],"products":["D","I","CO","MTF"],"broker":"UPSTOX","user_id":"AB1234","user_name":"Test User","order_types":["MARKET","LIMIT","SL","SL-M"],"user_type":"individual","poa":true,"is_active":true}}""";

    private const string FundsAnswer =
        """{"status":"success","data":{"commodity":{"used_margin":0,"payin_amount":0,"span_margin":0,"adhoc_margin":0,"notional_cash":0,"available_margin":0,"exposure_margin":0},"equity":{"used_margin":4321.25,"payin_amount":0,"span_margin":3000,"adhoc_margin":0,"notional_cash":0,"available_margin":125000.5,"exposure_margin":1321.25}}}""";

    private const string PositionsAnswer =
        """{"status":"success","data":[{"exchange":"NFO","multiplier":1.0,"value":19500.0,"pnl":1950.0,"product":"I","instrument_token":"NSE_FO|52618","average_price":150.0,"buy_value":19500.0,"overnight_quantity":0,"day_buy_value":19500.0,"day_buy_price":150.0,"overnight_buy_amount":0.0,"overnight_buy_quantity":0,"day_buy_quantity":130,"day_sell_value":0.0,"day_sell_price":0.0,"overnight_sell_amount":0.0,"overnight_sell_quantity":0,"day_sell_quantity":0,"quantity":130,"last_price":165.0,"unrealised":1950.0,"realised":0.0,"sell_value":0.0,"trading_symbol":"NIFTY26DEC26000CE","tradingsymbol":"NIFTY26DEC26000CE","close_price":140.0,"buy_price":150.0,"sell_price":0.0}]}""";

    private const string HoldingsAnswer =
        """{"status":"success","data":[{"isin":"inf204kb14i2","cnc_used_quantity":0,"collateral_type":"WC","company_name":"NIPPON INDIA ETF NIFTY BEES","haircut":0.2,"product":"D","quantity":10,"trading_symbol":"NIFTYBEES","tradingsymbol":"NIFTYBEES","last_price":290.5,"close_price":289.0,"pnl":105.0,"day_change":1.5,"day_change_percentage":0.52,"instrument_token":"NSE_EQ|INF204KB14I2","average_price":280.0,"collateral_quantity":0,"collateral_update_quantity":0,"t1_quantity":0,"exchange":"NSE"}]}""";

    private static Dictionary<string, string> Form(string body) =>
        body.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The login flow and the account client over a fake Upstox and an in-memory session store.</summary>
    private sealed class Kit
    {
        public readonly FakeBroker Upstox = new();
        public readonly ConcurrentBag<BrokerSession> Saved = [];
        public readonly List<string> Refused = [];
        public readonly Clock Time = new(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.FromMinutes(330)));
        public readonly UpstoxLoginFlow Login;
        public readonly UpstoxApiClient Api;
        public readonly IBrokerSessionStore Sessions;
        private BrokerSession? _current;

        public Kit(bool withCredentials = true, string pinnedUser = "")
        {
            var settings = new Monitor<UpstoxSettings>(new UpstoxSettings { UserId = pinnedUser });
            var credentials = BrokerOAuthTests.Stub<IBrokerCredentialsProvider>.Create((name, _) => name == "GetAsync"
                ? Task.FromResult(withCredentials
                    ? new BrokerCredentials(ApiKey, ApiSecret, Redirect, null, "database", "admin", null)
                    : new BrokerCredentials(string.Empty, string.Empty, string.Empty, null, "none", null, null))
                : throw new NotSupportedException(name));
            Sessions = BrokerOAuthTests.Stub<IBrokerSessionStore>.Create((name, args) => name switch
            {
                "SaveAsync" => Save((BrokerSession)args![0]!),
                "GetForProviderAsync" => Task.FromResult(args![0] as string == "upstox" ? _current : null),
                "MarkTokenRefusedAsync" => Refuse((string)args![1]!),
                _ => throw new NotSupportedException(name),
            });
            var factory = new Factory(Upstox);
            Login = new UpstoxLoginFlow(settings, credentials, Sessions, factory, NullLogger<UpstoxLoginFlow>.Instance, Time);
            Api = new UpstoxApiClient(factory, Sessions, settings, NullLogger<UpstoxApiClient>.Instance, Time);
        }

        public void SignedIn(string token, DateTime savedUtc) =>
            _current = new BrokerSession { ProviderKey = "upstox", BrokerName = "UPSTOX", AccessToken = token, UpdatedUtc = savedUtc };

        private Task Save(BrokerSession session)
        {
            Saved.Add(session);
            return Task.CompletedTask;
        }

        private Task<bool> Refuse(string token)
        {
            Refused.Add(token);
            return Task.FromResult(true);
        }
    }

    /// <summary>The Connectors page's Connect and the Upstox callback, with a signed-in administrator.</summary>
    private sealed class Desk : IDisposable
    {
        public readonly Kit Kit = new();
        public readonly BrokerOAuthStates States;
        private readonly UserSession _session = new() { UserId = 1, CreatedUtc = DateTime.UtcNow, ExpiresUtc = DateTime.UtcNow.AddDays(1) };
        private readonly TradingDbContext _db = new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private readonly IProviderRegistry _registry = BrokerOAuthTests.Stub<IProviderRegistry>.Create((name, _) => throw new NotSupportedException(name));

        public Desk()
        {
            States = new BrokerOAuthStates();
            _db.AppUsers.Add(new AppUser { Id = 1, UserName = "admin", Role = UserRoles.Admin, IsActive = true });
            _db.UserSessions.Add(_session);
            _db.SaveChanges();
        }

        private BrokerOAuthFlow Flow() => new(States, _registry, _db);

        private static DefaultHttpContext Context(string? cookie)
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("openfno.test");
            if (cookie is not null) context.Request.Headers.Cookie = $"{BrokerOAuthStates.CookieName}={cookie}";
            return context;
        }

        /// <summary>Presses Connect on <paramref name="providerKey"/>'s page; returns the state, the browser cookie and the login URL.</summary>
        public async Task<(string State, string Cookie, string Url)> ConnectAsync(string providerKey = "upstox")
        {
            var context = Context(null);
            var now = DateTimeOffset.UtcNow;
            context.User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Role, UserRoles.Admin),
                new Claim("sid", _session.Id.ToString()),
                new Claim("iat", now.ToUnixTimeSeconds().ToString()), new Claim("exp", now.AddHours(1).ToUnixTimeSeconds().ToString()),
            ], "test"));

            string url;
            if (providerKey == "upstox")
            {
                var catalog = BrokerOAuthTests.Stub<IProviderCatalog>.Create((_, _) => UpstoxProvider.Descriptor);
                var providers = new ProvidersController(catalog, _registry, null!, null!, Kit.Sessions, _db,
                    NullLogger<ProvidersController>.Instance, [Kit.Login], Flow())
                { ControllerContext = new() { HttpContext = context } };
                var result = Assert.IsType<OkObjectResult>(await providers.GetAuthUrl("upstox", default));
                url = JsonSerializer.SerializeToElement(result.Value).GetProperty("authUrl").GetString()!;
            }
            else
            {
                // A sign-in started for another connector, whose redirect lands here by mistake.
                url = await Flow().BeginAsync(context, providerKey, state => Task.FromResult($"https://broker.example/authorize?state={state}"), default);
            }

            string cookie = context.Response.Headers.SetCookie.ToString().Split(';')[0].Split('=', 2)[1];
            return (Uri.UnescapeDataString(url.Split("state=")[1]), cookie, url);
        }

        public UpstoxController Callback(string? cookie) =>
            new(Kit.Login, Kit.Api, Flow()) { ControllerContext = new() { HttpContext = Context(cookie) } };

        public void Dispose() => _db.Dispose();
    }
}
