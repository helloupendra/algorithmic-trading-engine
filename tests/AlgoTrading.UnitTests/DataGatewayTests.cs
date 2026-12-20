using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.DataGateway;
using AlgoTrading.Api.Services.Today;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Ai;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The read-only data gateway Ira's server reads the desk through: the data token (made by an admin, kept only as a
/// SHA-256, revoked or expired at once, opening the gateway's GETs and nothing else), its rate limit and activity log,
/// every endpoint's parameters refused in words, and each endpoint's answer over seeded data. The host is the API's own
/// policies and schemes over EF's in-memory store; the clock is fixed at Thursday 3 Dec 2026, 12:00 IST.
/// </summary>
public sealed partial class DataGatewayTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly DateTime Now = Ist(Today, 12, 0);
    private static readonly DateOnly Expiry = new(2026, 12, 8);

    private readonly RunnerDesk _desk = new();
    private readonly DhanTestKit.Clock _clock = new(Now);
    private readonly DataGatewayOptions _options = new();

    /// <summary>The desk's state directory and repository root for the server answer: its deploy and archive records.</summary>
    private readonly string _state = Directory.CreateTempSubdirectory("gateway-desk-state-").FullName;

    public void Dispose()
    {
        _desk.Dispose();
        Directory.Delete(_state, recursive: true);
    }

    // ---------------------------------------------------------------- the token: what it opens

    [Fact]
    public async Task A_data_token_opens_the_gateway_and_nothing_else()
    {
        await using var host = await StartAsync();
        string token = await host.MakeTokenAsync();

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/catalog", token)).Status);

        // Every other kind of endpoint: signed-in, admin, Admin+Service, the phone token's, the token admin itself.
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/probe/signed-in", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Post, "/probe/admin", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/probe/service", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Post, "/probe/phone", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/api/Ira/data-tokens", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", token, new { label = "more" })).Status);

        // And the gateway takes no other credential: an admin's or the Service account's JWT, a phone token, nothing.
        foreach (string? other in new[] { Jwt(RunnerDesk.AdminId, "admin", UserRoles.Admin), Jwt(99, "engine", UserRoles.Service), "ira_" + new string('a', 43), null })
        {
            var refused = await host.GetAsync("/api/data/news", other);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
            Assert.Contains("\"error\"", refused.Body);
        }

        // The console's sign-in still opens its own endpoints: the host is not simply refusing everything.
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/probe/signed-in", Jwt(RunnerDesk.AdminId, "admin", UserRoles.Admin))).Status);
    }

    [Fact]
    public void Only_the_gateway_takes_the_data_token_and_every_gateway_action_is_a_GET_under_api_data()
    {
        var api = typeof(DataGatewayController).Assembly;
        var controllers = api.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract).ToList();
        Assert.Contains(typeof(DataGatewayController), controllers);

        foreach (var controller in controllers)
        {
            foreach (var action in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var authorize = controller.GetCustomAttributes<AuthorizeAttribute>(true).Concat(action.GetCustomAttributes<AuthorizeAttribute>(true)).ToList();
                bool takesDataToken = authorize.Any(a => a.Policy == AuthorizationPolicies.IraData
                    || (a.AuthenticationSchemes?.Contains(IraDataAuthentication.Scheme, StringComparison.Ordinal) ?? false));
                Assert.True(!takesDataToken || controller == typeof(DataGatewayController), $"{controller.Name}.{action.Name} takes the data token.");
            }
        }

        var route = typeof(DataGatewayController).GetCustomAttribute<RouteAttribute>()!;
        Assert.Equal(DataGatewayRoutes.Prefix.TrimStart('/'), route.Template);
        Assert.Equal(AuthorizationPolicies.IraData, typeof(DataGatewayController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Null(typeof(DataGatewayController).GetCustomAttribute<AllowAnonymousAttribute>());
        var actions = typeof(DataGatewayController).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
        Assert.Equal(14, actions.Length);
        foreach (var action in actions)
        {
            var verbs = action.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().SelectMany(a => a.HttpMethods).ToList();
            Assert.Equal(["GET"], verbs);
            Assert.Empty(action.GetCustomAttributes<AuthorizeAttribute>());
            Assert.Empty(action.GetCustomAttributes<AllowAnonymousAttribute>());
        }
    }

    [Fact]
    public void A_token_has_its_own_prefix_and_neither_Ira_scheme_reads_the_other_s()
    {
        string token = IraDataTokens.NewSecret();
        Assert.Equal(IraDataTokens.Length, token.Length);
        Assert.True(IraDataTokens.IsShape(token));
        Assert.Null(AlgoTrading.Api.Services.AiPhone.IraPhoneTokens.FromAuthorization("Bearer " + token));
        Assert.Null(IraDataTokens.FromAuthorization("Bearer ira_" + new string('a', 43)));
        Assert.Null(IraDataTokens.FromAuthorization("Bearer eyJhbGciOi.x.y"));
        Assert.False(IraDataTokens.IsShape("irad_short"));
    }

    // ---------------------------------------------------------------- the token: made, kept, revoked

    [Fact]
    public async Task A_token_is_shown_once_kept_as_its_hash_and_never_logged()
    {
        await using var host = await StartAsync();
        var made = JsonNode.Parse((await host.SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", host.Admin, new { label = "Ira server", expiresInDays = 90 })).Body)!;
        string token = made["token"]!.GetValue<string>();

        Assert.StartsWith(IraDataTokens.Prefix, token);
        await using (var db = _desk.Db())
        {
            var row = await db.IraDataTokens.SingleAsync();
            Assert.Equal(IraDataTokens.Hash(token), row.TokenHash);
            Assert.Equal((RunnerDesk.AdminId, "admin", Now.AddDays(90)), (row.CreatedByUserId, row.CreatedByUserName, row.ExpiresUtc!.Value));
            Assert.DoesNotContain(token[IraDataTokens.Prefix.Length..], JsonSerializer.Serialize(row));
        }

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/catalog", token)).Status);
        var listed = await host.GetAsync("/api/Ira/data-tokens", host.Admin);
        Assert.DoesNotContain(token, listed.Body);
        Assert.Equal("active", JsonNode.Parse(listed.Body)!["tokens"]![0]!["state"]!.GetValue<string>());
        Assert.NotNull(JsonNode.Parse(listed.Body)!["tokens"]![0]!["lastUsedUtc"]);

        // A trader cannot make one, nor can a bad request.
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", Jwt(RunnerDesk.TraderId, "coderforchange", UserRoles.Trader), new { label = "x" })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await host.SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", host.Admin, new { label = " " })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await host.SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", host.Admin, new { label = "x", expiresInDays = 0 })).Status);

        Assert.Contains(host.Logs.Entries, e => e.Message.Contains("made data token #1 (Ira server)", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Entries, e => e.Message.Contains(token[IraDataTokens.Prefix.Length..], StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_revoked_or_expired_token_or_one_whose_maker_is_no_longer_an_admin_is_refused_at_once()
    {
        await using var host = await StartAsync();

        // Revoked: from the next call on.
        string revoked = await host.MakeTokenAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/catalog", revoked)).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Delete, "/api/Ira/data-tokens/1", host.Admin)).Status);
        var after = await host.GetAsync("/api/data/catalog", revoked);
        Assert.Equal(HttpStatusCode.Unauthorized, after.Status);
        Assert.Equal(IraDataAuthentication.RefusedText, Error(after.Body));
        Assert.Equal(HttpStatusCode.NotFound, (await host.SendAsync(HttpMethod.Delete, "/api/Ira/data-tokens/1", host.Admin)).Status);

        // Expired: a day's token, two days on.
        string expiring = await host.MakeTokenAsync(expiresInDays: 1);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/catalog", expiring)).Status);
        _clock.UtcNow = Now.AddDays(2);
        var expired = await host.GetAsync("/api/data/catalog", expiring);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.Status);
        Assert.Equal(IraDataAuthentication.ExpiredText, Error(expired.Body));
        Assert.Equal("expired", JsonNode.Parse((await host.GetAsync("/api/Ira/data-tokens", host.Admin)).Body)!["tokens"]![0]!["state"]!.GetValue<string>());

        // Its maker is no longer an admin.
        string orphan = await host.MakeTokenAsync();
        await using (var db = _desk.Db())
        {
            (await db.AppUsers.SingleAsync(u => u.Id == RunnerDesk.AdminId)).Role = UserRoles.Trader;
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/api/data/catalog", orphan)).Status);

        // A made-up token of the right shape, and the gateway switched off.
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/api/data/catalog", IraDataTokens.NewSecret())).Status);
        _options.Enabled = false;
        Assert.Equal(IraDataTokens.OffText, Error((await host.GetAsync("/api/data/catalog", orphan)).Body));
    }

    [Fact]
    public async Task A_token_over_its_calls_a_minute_is_refused_with_retry_after()
    {
        _options.RequestsPerMinute = 2;
        await using var host = await StartAsync();
        string token = await host.MakeTokenAsync();

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/catalog", token)).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/catalog", token)).Status);
        var third = await host.GetAsync("/api/data/catalog", token);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.Status);
        Assert.True(int.Parse(third.Headers.RetryAfter!.ToString(), System.Globalization.CultureInfo.InvariantCulture) >= 1);
        Assert.Contains("2 a minute", Error(third.Body));

        // Another token has its own minute.
        string other = await host.MakeTokenAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/catalog", other)).Status);
    }

    [Fact]
    public async Task Every_call_with_a_data_token_is_in_the_activity_log_and_a_stranger_s_probe_is_not()
    {
        await using var host = await StartAsync();
        SeedNews();
        string token = await host.MakeTokenAsync();

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/news?q=order&limit=5", token)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.GetAsync("/api/data/news?limt=5", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/api/data/news", IraDataTokens.NewSecret())).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/api/data/news", null)).Status);

        await using var db = _desk.Db();
        var rows = await db.ActivityLog.Where(a => a.Module == "ira-data").OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(3, rows.Count);

        var ok = rows[0];
        Assert.Equal(("GET", "/api/data/news", 200, true), (ok.Method, ok.Path, ok.StatusCode, ok.Succeeded));
        Assert.Equal(("Ira data #1 (Ira server)", IraDataAuthentication.Scheme, (long?)null), (ok.UserName, ok.Role, ok.UserId));
        Assert.Equal("Ira data: news q=order&limit=5", ok.Summary);
        Assert.Equal(("ira-data-token", "1"), (ok.TargetType, ok.TargetId));
        Assert.Equal(400, rows[1].StatusCode);
        Assert.Equal((401, "anonymous"), (rows[2].StatusCode, rows[2].UserName));
        Assert.Equal($"Ira data: news (refused: {IraDataAuthentication.RefusedText})", rows[2].Summary);
    }

    // ---------------------------------------------------------------- parameters

    [Theory]
    [InlineData("/api/data/news?limt=5", "'limt' is not a parameter of this endpoint. It takes: q, symbol, sentiment, from, to, limit.")]
    [InlineData("/api/data/news?limit=500", "limit is a whole number from 1 to 50.")]
    [InlineData("/api/data/news?limit=5&limit=6", "Give 'limit' once.")]
    [InlineData("/api/data/news?from=3-12-2026", "from is a date as yyyy-MM-dd (IST), or today or yesterday.")]
    [InlineData("/api/data/news?from=2026-12-03&to=2026-12-01", "from is after to.")]
    [InlineData("/api/data/news?from=2026-01-01", "From from to to is at most 92 days; ask for a shorter range.")]
    [InlineData("/api/data/news?to=2026-12-09", "to is in the future; today is 2026-12-03 (IST).")]
    [InlineData("/api/data/news?sentiment=bullish", "sentiment is one of: positive, negative, neutral.")]
    [InlineData("/api/data/news?symbol=NIFTY", "News is filed by company, and NIFTY 50 is not an NSE share. For news about an index, search for it: q=NIFTY 50.")]
    [InlineData("/api/data/movers?category=price-gainers&segment=fno", "price-gainers is not a fno ranking. The fno rankings are: oi-gainers, oi-losers, volume, option-oi-gainers, index-option-oi, index-option-volume, pcr.")]
    [InlineData("/api/data/movers?at=2026-12-04 10:00", "at is in the future.")]
    [InlineData("/api/data/company-info", "symbol is required, for example symbol=RELIANCE.")]
    [InlineData("/api/data/company-info?symbol=NIFTY", "Company Info is for NSE shares; NIFTY 50 is not one. Use symbol=RELIANCE.")]
    [InlineData("/api/data/technical?symbol=RELIANCE&interval=30", "interval is D (daily, the default), 1, 5 or 15 (minutes).")]
    [InlineData("/api/data/option-chain?underlying=NIFTY&strikes=60", "strikes is a whole number from 1 to 25.")]
    [InlineData("/api/data/option-chain?underlying=NIFTY&at=tomorrow", "at is a time as yyyy-MM-dd HH:mm (IST), an ISO time with its offset, a date, or now.")]
    [InlineData("/api/data/price-history?symbol=NIFTY&interval=hour", "interval is day (the default), 15m or 5m.")]
    [InlineData("/api/data/price-history?symbol=NIFTY&date=2026-12-02", "date is for intraday bars (interval=5m or 15m); for days, give from and to.")]
    [InlineData("/api/data/price-history?symbol=NIFTY&interval=5m&from=2026-12-01", "For intraday bars, from is a time of day (HH:mm, IST); give the day as date=yyyy-MM-dd.")]
    [InlineData("/api/data/price-history?symbol=NIFTY&from=2019-01-01", "From from to to is at most 1830 days; ask for a shorter range.")]
    [InlineData("/api/data/runs?view=trades&from=2026-12-01", "view=trades is one day: give date=yyyy-MM-dd (today by default), not from and to.")]
    [InlineData("/api/data/runs?from=2026-10-01", "From from to to is at most 31 days; ask for a shorter range.")]
    [InlineData("/api/data/catalog?verbose=true", "'verbose' is not a parameter: this endpoint takes none.")]
    [InlineData("/api/data/server?verbose=true", "'verbose' is not a parameter: this endpoint takes none.")]
    [InlineData("/api/data/desk?date=2026-12-02", "'date' is not a parameter: this endpoint takes none.")]
    [InlineData("/api/data/live-runs?state=open", "state is one of: all, live, stopped.")]
    [InlineData("/api/data/live-runs?limit=101", "limit is a whole number from 1 to 100.")]
    [InlineData("/api/data/positions?limit=0", "limit is a whole number from 1 to 200.")]
    [InlineData("/api/data/incidents?state=closed", "state is one of: open, all.")]
    [InlineData("/api/data/incidents?since=2026-12-01", "since is for state=all; state=open lists every open incident, whatever its age.")]
    [InlineData("/api/data/incidents?state=all&since=2026-10-01", "since is at most 31 days back: 2026-11-02 or later.")]
    [InlineData("/api/data/incidents?severity=urgent", "severity is one of: critical, high, medium, low.")]
    [InlineData("/api/data/risk?view=runs", "'view' is not a parameter of this endpoint. It takes: account.")]
    public async Task A_parameter_out_of_bounds_is_refused_with_what_is_accepted(string path, string error)
    {
        await using var host = await StartAsync();
        var answer = await host.GetAsync(path, await host.MakeTokenAsync());
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.Equal(error, Error(answer.Body));
    }

    [Theory]
    [InlineData("/api/data/price-history?symbol=RELIANCX", "RELIANCX (NSE:RELIANCX-EQ) is not in the instrument master.")]
    [InlineData("/api/data/price-history?symbol=NSE:FOO-EQ;DROP", "is not a symbol.")]
    [InlineData("/api/data/option-chain?underlying=GOLDBEES", "GOLDBEES is not an underlying in the instrument master.")]
    [InlineData("/api/data/news?symbol=TATAX", "TATAX (NSE:TATAX-EQ) is not in the instrument master.")]
    public async Task A_symbol_the_instrument_master_does_not_hold_is_refused(string path, string fragment)
    {
        await using var host = await StartAsync();
        var answer = await host.GetAsync(path, await host.MakeTokenAsync());
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.Contains(fragment, Error(answer.Body));
    }

    // ---------------------------------------------------------------- the endpoints

    [Fact]
    public async Task News_is_searched_by_words_stock_sentiment_and_days_newest_first()
    {
        await using var host = await StartAsync();
        SeedNews();
        string token = await host.MakeTokenAsync();

        var all = await host.JsonAsync("/api/data/news", token);
        Assert.Equal("news", all["dataset"]!.GetValue<string>());
        Assert.Equal("2026-12-03 11:30", all["asOfIst"]!.GetValue<string>());
        Assert.Equal(GatewayNews.Source, all["source"]!.GetValue<string>());
        Assert.Equal(("2026-11-27", "2026-12-03", 20), (all["query"]!["from"]!.GetValue<string>(), all["query"]!["to"]!.GetValue<string>(), all["query"]!["limit"]!.GetValue<int>()));
        Assert.Equal(["Reliance shares slip on a block deal", "Infosys signs a deal with a European bank", "Reliance Industries wins ₹500 crore order from ONGC", "RBI keeps the repo rate unchanged"], Titles(all));

        var first = all["items"]![2]!;
        Assert.Equal(("2026-12-03 10:00", "2026-12-03", "positive", "RELIANCE", "Reliance Industries Ltd"),
            (first["seenIst"]!.GetValue<string>(), first["publishedOn"]!.GetValue<string>(), first["sentiment"]!.GetValue<string>(), first["symbol"]!.GetValue<string>(), first["company"]!.GetValue<string>()));
        Assert.Null(all["items"]![3]!["symbol"]);    // market-wide: no symbol, left out rather than ""

        Assert.Equal(["Reliance Industries wins ₹500 crore order from ONGC"], Titles(await host.JsonAsync("/api/data/news?q=order", token)));
        Assert.Equal(["Reliance shares slip on a block deal", "Reliance Industries wins ₹500 crore order from ONGC"], Titles(await host.JsonAsync("/api/data/news?symbol=RELIANCE", token)));
        Assert.Equal(["Reliance shares slip on a block deal", "Reliance Industries wins ₹500 crore order from ONGC", "Reliance sets its AGM date"],
            Titles(await host.JsonAsync("/api/data/news?symbol=NSE:RELIANCE-EQ&from=2026-11-01", token)));
        Assert.Equal(["Reliance shares slip on a block deal"], Titles(await host.JsonAsync("/api/data/news?sentiment=negative", token)));

        var one = await host.JsonAsync("/api/data/news?limit=1", token);
        Assert.Equal((1, true), (one["rows"]!.GetValue<int>(), one["truncated"]!.GetValue<bool>()));

        var none = await host.JsonAsync("/api/data/news?q=merger", token);
        Assert.Equal(0, none["rows"]!.GetValue<int>());
        Assert.Null(none["asOfIst"]);
        Assert.StartsWith("No headline matched.", none["note"]!.GetValue<string>());
    }

    [Fact]
    public async Task Movers_come_from_one_snapshot_by_category_and_the_pcr_ranking_orders_strikes_by_their_ratio()
    {
        await using var host = await StartAsync();
        SeedMovers();
        string token = await host.MakeTokenAsync();

        var all = await host.JsonAsync("/api/data/movers", token);
        Assert.Equal("2026-12-03 11:00", all["asOfIst"]!.GetValue<string>());
        Assert.Equal(GatewayMovers.Categories.Length, all["items"]!.AsArray().Count);
        Assert.Equal(("all", 5, "rows per ranking"), (all["query"]!["category"]!.GetValue<string>(), all["query"]!["limit"]!.GetValue<int>(), all["query"]!["limitIs"]!.GetValue<string>()));

        var gainers = (await host.JsonAsync("/api/data/movers?category=price-gainers", token))["items"]![0]!;
        Assert.Equal("cash", gainers["segment"]!.GetValue<string>());
        var kaynes = gainers["rows"]![0]!;
        Assert.Equal((1, "KAYNES", 2940m, 8.65m), (kaynes["rank"]!.GetValue<int>(), kaynes["symbol"]!.GetValue<string>(), kaynes["lastPrice"]!.GetValue<decimal>(), kaynes["changePercent"]!.GetValue<decimal>()));
        Assert.Null(kaynes["openInterest"]);    // a share's row carries no OI
        Assert.Null(kaynes["strike"]);

        var pcr = (await host.JsonAsync("/api/data/movers?category=pcr", token))["items"]![0]!["rows"]!.AsArray();
        Assert.Equal([("NIFTY-Dec2026-25000-PE", 2.66m), ("NIFTY-Dec2026-25500-PE", 1.86m), ("NIFTY-Dec2026-26000-CE", 0.73m)],
            pcr.Select(r => (r!["symbol"]!.GetValue<string>(), r["putCallRatio"]!.GetValue<decimal>())));
        Assert.Equal([1, 2, 3], pcr.Select(r => r!["rank"]!.GetValue<int>()));
        Assert.Equal((25000m, "2026-12-29"), (pcr[0]!["strike"]!.GetValue<decimal>(), pcr[0]!["expiry"]!.GetValue<string>()));

        var earlier = await host.JsonAsync("/api/data/movers?category=price-gainers&at=2026-12-03 10:50", token);
        Assert.Equal("2026-12-03 10:45", earlier["asOfIst"]!.GetValue<string>());
        Assert.Equal("TITAN", earlier["items"]![0]!["rows"]![0]!["symbol"]!.GetValue<string>());

        var cut = await host.JsonAsync("/api/data/movers?category=price-gainers&limit=1", token);
        Assert.Equal((1, true), (cut["rows"]!.GetValue<int>(), cut["truncated"]!.GetValue<bool>()));

        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/api/data/movers?at=2026-12-02 10:00", token)).Status);
    }

    [Fact]
    public async Task Company_info_is_the_latest_week_and_its_change_against_weeks_before()
    {
        await using var host = await StartAsync();
        SeedCompanyInfo();
        string token = await host.MakeTokenAsync();

        var answer = await host.JsonAsync("/api/data/company-info?symbol=RELIANCE", token);
        var data = answer["data"]!;
        Assert.Equal(("RELIANCE", "2026-11-30", 2), (data["symbol"]!.GetValue<string>(), data["weekOf"]!.GetValue<string>(), answer["rows"]!.GetValue<int>()));
        Assert.Equal((25.4m, 50.1m), (data["pe"]!.GetValue<decimal>(), data["holding"]!["promoterPercent"]!.GetValue<decimal>()));
        Assert.Equal(("2026-08-31", 13), (data["comparedWith"]!["weekOf"]!.GetValue<string>(), data["comparedWith"]!["weeksBefore"]!.GetValue<int>()));
        Assert.Equal((0.1m, -0.8m, 0.5m, 1.2m), (data["change"]!["promoterPoints"]!.GetValue<decimal>(), data["change"]!["fiiPoints"]!.GetValue<decimal>(),
            data["change"]!["diiPoints"]!.GetValue<decimal>(), data["change"]!["pe"]!.GetValue<decimal>()));
        Assert.Equal(5m, data["change"]!["marketCapPercent"]!.GetValue<decimal>());
        Assert.Null(data["dhan"]);    // Dhan's whole answer stays out

        // Fewer weeks than asked: compared with the oldest, and said so.
        var longer = await host.JsonAsync("/api/data/company-info?symbol=RELIANCE&weeks=52", token);
        Assert.Equal("2026-08-31", longer["data"]!["comparedWith"]!["weekOf"]!.GetValue<string>());
        Assert.Contains("less than 52 weeks back", longer["note"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/api/data/company-info?symbol=INFY", token)).Status);
    }

    [Fact]
    public async Task Technical_is_the_console_s_answer_behind_the_gateway_s_token()
    {
        await using var host = await StartAsync();
        string token = await host.MakeTokenAsync();

        var answer = await host.JsonAsync("/api/data/technical?symbol=RELIANCE", token);
        Assert.Equal(("technical", "NSE:RELIANCE-EQ", "D"), (answer["dataset"]!.GetValue<string>(), answer["query"]!["symbol"]!.GetValue<string>(), answer["query"]!["interval"]!.GetValue<string>()));
        var indicators = answer["data"]!["indicators"]!.AsArray();
        Assert.Contains(indicators, i => i!["id"]!.GetValue<string>() == "RSI_14" && i["value"]!.GetValue<double>() == 62.45);
        Assert.NotNull(answer["asOfIst"]);    // when Dhan answered
        var (path, _) = Assert.Single(host.Dhan.Requests);
        Assert.Equal("/v2/data/technical", path);

        // A second ask within the candle is the cache's: Dhan is not asked again.
        await host.JsonAsync("/api/data/technical?symbol=RELIANCE&interval=D", token);
        Assert.Single(host.Dhan.Requests);
    }

    [Fact]
    public async Task The_option_chain_is_one_capture_around_the_money_with_the_whole_chain_s_figures()
    {
        await using var host = await StartAsync();
        SeedChain();
        string token = await host.MakeTokenAsync();

        var answer = await host.JsonAsync("/api/data/option-chain?underlying=NIFTY 50&strikes=3", token);
        Assert.Equal(("option-chain", "2026-12-03 11:00"), (answer["dataset"]!.GetValue<string>(), answer["asOfIst"]!.GetValue<string>()));
        Assert.StartsWith("Dhan's option chain API", answer["source"]!.GetValue<string>());
        Assert.Equal(("NIFTY", "2026-12-08"), (answer["query"]!["underlying"]!.GetValue<string>(), answer["query"]!["expiry"]!.GetValue<string>()));

        var items = answer["items"]!.AsArray();
        Assert.Equal([25850m, 25900m, 25950m, 26000m, 26050m, 26100m, 26150m], items.Select(i => i!["strike"]!.GetValue<decimal>()));
        Assert.True(items[3]!["atm"]!.GetValue<bool>());
        Assert.Null(items[2]!["atm"]);
        Assert.Equal((7, true), (answer["rows"]!.GetValue<int>(), answer["truncated"]!.GetValue<bool>()));
        Assert.Equal((12.5m, 0.5m), (items[3]!["callIvPercent"]!.GetValue<decimal>(), items[3]!["callDelta"]!.GetValue<decimal>()));

        var summary = answer["summary"]!;
        Assert.Equal((26010m, 26000m, 5, 21), (summary["spot"]!.GetValue<decimal>(), summary["atmStrike"]!.GetValue<decimal>(),
            summary["daysToExpiry"]!.GetValue<int>(), summary["strikesRecorded"]!.GetValue<int>()));
        long calls = summary["totalCallOi"]!.GetValue<long>(), puts = summary["totalPutOi"]!.GetValue<long>();
        Assert.Equal(Math.Round((decimal)puts / calls, 2), summary["putCallRatio"]!.GetValue<decimal>());
        Assert.NotNull(summary["maxPain"]);

        // As at an earlier moment: the capture before it.
        Assert.Equal("2026-12-03 10:00", (await host.JsonAsync("/api/data/option-chain?underlying=NIFTY&at=2026-12-03 10:30", token))["asOfIst"]!.GetValue<string>());
        // A weekend after it reads back to Thursday's last capture.
        _clock.UtcNow = Ist(new DateOnly(2026, 12, 6), 10, 0);
        Assert.Equal("2026-12-03 11:00", (await host.JsonAsync("/api/data/option-chain?underlying=NIFTY", token))["asOfIst"]!.GetValue<string>());
        // Nothing in the week before the time asked.
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/api/data/option-chain?underlying=NIFTY&at=2026-11-20 10:00", token)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/api/data/option-chain?underlying=BANKNIFTY", token)).Status);
    }

    [Fact]
    public async Task Price_history_gives_days_with_today_from_the_live_bars_and_one_day_s_bars_added_up()
    {
        await using var host = await StartAsync();
        SeedPrices();
        string token = await host.MakeTokenAsync();

        var days = await host.JsonAsync("/api/data/price-history?symbol=NIFTY", token);
        var rows = days["items"]!.AsArray();
        Assert.Equal(("NSE:NIFTY50-INDEX", "NIFTY 50", "day"), (days["query"]!["symbol"]!.GetValue<string>(), days["query"]!["name"]!.GetValue<string>(), days["query"]!["interval"]!.GetValue<string>()));
        Assert.Equal(9, rows.Count);
        Assert.Equal(("2026-11-23", "2026-12-03"), (rows[0]!["date"]!.GetValue<string>(), rows[^1]!["date"]!.GetValue<string>()));
        Assert.Equal("live 1-minute bars (so far)", rows[^1]!["basis"]!.GetValue<string>());
        Assert.Null(rows[0]!["basis"]);
        Assert.Equal(Math.Round((26010m - 26000m) / 26000m * 100m, 2), rows[1]!["changePercent"]!.GetValue<decimal>());
        Assert.Equal("2026-12-03 12:00", days["asOfIst"]!.GetValue<string>());    // the end of the last live bar, 11:59
        Assert.Equal(("2026-11-23", 9), (days["summary"]!["from"]!.GetValue<string>(), days["summary"]!["days"]!.GetValue<int>()));

        var newest = await host.JsonAsync("/api/data/price-history?symbol=NIFTY&limit=3", token);
        Assert.Equal((3, true), (newest["rows"]!.GetValue<int>(), newest["truncated"]!.GetValue<bool>()));
        Assert.Equal("2026-12-01", newest["items"]![0]!["date"]!.GetValue<string>());
        Assert.Equal(9, newest["summary"]!["days"]!.GetValue<int>());

        // A past day's 15-minute bars, from its 5-minute candles.
        var bars = await host.JsonAsync("/api/data/price-history?symbol=NIFTY&interval=15m&date=2026-12-02", token);
        var summary = bars["summary"]!;
        Assert.Equal(("5-minute candles, added up", 25, 26060m), (summary["basis"]!.GetValue<string>(), summary["bars"]!.GetValue<int>(), summary["previousClose"]!.GetValue<decimal>()));
        Assert.Equal(("09:15", "15:15"), (bars["items"]![0]!["timeIst"]!.GetValue<string>(), bars["items"]!.AsArray()[^1]!["timeIst"]!.GetValue<string>()));
        Assert.Equal("2026-12-02 15:30", bars["asOfIst"]!.GetValue<string>());

        var window = await host.JsonAsync("/api/data/price-history?symbol=NIFTY&interval=5m&date=2026-12-02&from=09:15&to=09:30", token);
        Assert.Equal(["09:15", "09:20", "09:25", "09:30"], window["items"]!.AsArray().Select(b => b!["timeIst"]!.GetValue<string>()));

        // Today's 5-minute bars by default: the live 1-minute bars added up, the day so far.
        var today = await host.JsonAsync("/api/data/price-history?symbol=NIFTY&interval=5m", token);
        Assert.Equal(("2026-12-03", 33), (today["summary"]!["date"]!.GetValue<string>(), today["summary"]!["bars"]!.GetValue<int>()));
        Assert.Equal("live 1-minute bars, added up (the day so far)", today["summary"]!["basis"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/api/data/price-history?symbol=RELIANCE", token)).Status);
    }

    [Fact]
    public void Shorter_bars_add_up_on_the_IST_session_s_boundaries()
    {
        var minutes = Enumerable.Range(0, 30)
            .Select(m => new GatewayPriceHistory.Bar(Ist(Today, 9, 15).AddMinutes(m), 100 + m, 101 + m, 99 + m, 100.5m + m, 10))
            .ToList();
        var bars = GatewayPriceHistory.Aggregate(minutes, 15);

        Assert.Equal([Ist(Today, 9, 15), Ist(Today, 9, 30)], bars.Select(b => b.StartUtc));
        Assert.Equal((100m, 115m, 99m, 114.5m, 150L), (bars[0].Open, bars[0].High, bars[0].Low, bars[0].Close, bars[0].Volume));
    }

    [Fact]
    public async Task Runs_give_the_desk_s_net_by_day_by_strategy_and_one_day_s_trades()
    {
        await using var host = await StartAsync();
        SeedRuns();
        string token = await host.MakeTokenAsync();

        var days = await host.JsonAsync("/api/data/runs", token);
        Assert.Equal(["2026-12-03", "2026-12-02"], days["items"]!.AsArray().Select(d => d!["date"]!.GetValue<string>()));
        Assert.Equal((1500m, -500m), (days["items"]![0]!["netPnl"]!.GetValue<decimal>(), days["items"]![1]!["netPnl"]!.GetValue<decimal>()));
        Assert.Equal((2, 1000m), (days["summary"]!["runs"]!.GetValue<int>(), days["summary"]!["netPnl"]!.GetValue<decimal>()));

        var strategies = await host.JsonAsync("/api/data/runs?view=strategies", token);
        Assert.Equal(["Ghost", "TrendRider"], strategies["items"]!.AsArray().Select(s => s!["strategy"]!.GetValue<string>()));

        var mine = await host.JsonAsync("/api/data/runs?view=runs&account=coderforchange", token);
        var run = Assert.Single(mine["items"]!.AsArray())!;
        Assert.Equal(("Ghost", "coderforchange", "2026-12-03 09:20", 1500m), (run["strategy"]!.GetValue<string>(), run["account"]!.GetValue<string>(),
            run["startedIst"]!.GetValue<string>(), run["netPnl"]!.GetValue<decimal>()));

        var trades = await host.JsonAsync("/api/data/runs?view=trades", token);
        var leg = Assert.Single(trades["items"]!.AsArray())!;
        Assert.Equal(("NSE:NIFTY26DEC26000CE", "Closed", 1500m, "2026-12-03 10:00"), (leg["symbol"]!.GetValue<string>(), leg["status"]!.GetValue<string>(),
            leg["realizedPnl"]!.GetValue<decimal>(), leg["closedIst"]!.GetValue<string>()));
        Assert.Null(leg["unrealizedPnl"]);
        Assert.Equal("2026-12-02", (await host.JsonAsync("/api/data/runs?view=trades&date=2026-12-02", token))["query"]!["date"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_catalog_lists_every_endpoint_with_the_coverage_of_its_data()
    {
        await using var host = await StartAsync();
        SeedNews();
        SeedChain();
        SeedPrices();
        string token = await host.MakeTokenAsync();

        var catalog = await host.JsonAsync("/api/data/catalog", token);
        var endpoints = catalog["items"]!.AsArray();
        Assert.Equal(["/api/data/news", "/api/data/movers", "/api/data/company-info", "/api/data/technical", "/api/data/option-chain", "/api/data/price-history",
                "/api/data/runs", "/api/data/desk", "/api/data/live-runs", "/api/data/positions", "/api/data/incidents", "/api/data/risk", "/api/data/server"],
            endpoints.Select(e => e!["endpoint"]!.GetValue<string>()));
        Assert.Equal(13, catalog["rows"]!.GetValue<int>());
        Assert.Equal(["desk", "market", "server"], catalog["data"]!["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Equal("2026-12-03 11:30", endpoints[0]!["coverage"]!["lastSeenIst"]!.GetValue<string>());
        Assert.Equal(["NIFTY"], endpoints[4]!["coverage"]!["underlyings"]!.AsArray().Select(u => u!.GetValue<string>()));
        var nifty = endpoints[5]!["coverage"]!["indices"]!.AsArray().First(i => i!["symbol"]!.GetValue<string>() == "NSE:NIFTY50-INDEX" && i["interval"]!.GetValue<string>() == "day")!;
        Assert.Equal(("2026-11-23", "2026-12-02"), (nifty["from"]!.GetValue<string>(), nifty["to"]!.GetValue<string>()));
        Assert.Equal(_options.RequestsPerMinute, catalog["data"]!["limits"]!["callsPerMinute"]!.GetValue<int>());
        Assert.Contains("asOfIst", catalog["note"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- the server answer

    [Fact]
    public async Task The_server_answer_is_the_desk_s_health_and_configuration_part_by_part()
    {
        await using var host = await StartAsync();
        SeedDeskState();
        SeedFeeds();
        string token = await host.MakeTokenAsync();

        var answer = await host.JsonAsync("/api/data/server", token);
        Assert.Equal(("server", "2026-12-03 12:00", 0), (answer["dataset"]!.GetValue<string>(), answer["asOfIst"]!.GetValue<string>(), answer["query"]!.AsObject().Count));
        var data = answer["data"]!.AsObject();
        Assert.Equal(["server", "os", "cpu", "memory", "disk", "uptime", "load", "services", "api", "deploy", "database", "feeds", "archive"], data.Select(p => p.Key));
        Assert.Equal(data.Count, answer["rows"]!.GetValue<int>());
        Assert.Equal("the OpenFNO desk server", data["server"]!.GetValue<string>());

        // The deploy: the commit desk.sh recorded, and from the history the deploy that put it out (not the deferred one after it).
        var deploy = data["deploy"]!;
        Assert.Equal(("01234567", "Data gateway: the desk server's health", "2026-12-02 23:34", "ok", "API rebuilt and restarted"),
            (deploy["commit"]!.GetValue<string>(), deploy["subject"]!.GetValue<string>(), deploy["deployedIst"]!.GetValue<string>(),
             deploy["outcome"]!.GetValue<string>(), deploy["summary"]!.GetValue<string>()));

        // The feeds' own heartbeats this week, newest first; one a month old is left out, an error is flagged and not quoted.
        var feeds = data["feeds"]!.AsArray();
        Assert.Equal(["python-dhan-feed", "python-fyers-feed"], feeds.Select(f => f!["source"]!.GetValue<string>()));
        Assert.Equal(("Running", true, "2026-12-03 11:59", 5L, 2), (feeds[0]!["status"]!.GetValue<string>(), feeds[0]!["running"]!.GetValue<bool>(),
            feeds[0]!["lastHeartbeatIst"]!.GetValue<string>(), feeds[0]!["heartbeatAgeSeconds"]!.GetValue<long>(), feeds[0]!["symbols"]!.GetValue<int>()));
        Assert.Null(feeds[0]!["reportsAnError"]);
        Assert.Equal(("Disconnected", false, 72000L, true), (feeds[1]!["status"]!.GetValue<string>(), feeds[1]!["running"]!.GetValue<bool>(),
            feeds[1]!["heartbeatAgeSeconds"]!.GetValue<long>(), feeds[1]!["reportsAnError"]!.GetValue<bool>()));

        // The archive manifest: per table the newest day proven on Drive, and a day whose every attempt failed.
        var archive = data["archive"]!;
        Assert.Equal(("2026-12-03 06:15", 1), (archive["lastArchivedIst"]!.GetValue<string>(), archive["unverifiedDays"]!.GetValue<int>()));
        Assert.Equal([("live_ticks", "2026-12-02", 0), ("option_chain_snapshots", "2026-12-02", 1)], archive["tables"]!.AsArray()
            .Select(t => (t!["table"]!.GetValue<string>(), t["lastVerifiedDay"]!.GetValue<string>(), t["unverifiedDays"]!.GetValue<int>())));

        // EF's in-memory store here: the sizes say they cannot be read, rather than failing the answer.
        Assert.Equal("not readable: the database here is not PostgreSQL", data["database"]!.GetValue<string>());

        // The machine itself: read where this runs, or said not to be readable, never made up.
        Assert.Equal(Environment.ProcessorCount, data["cpu"]!["cores"]!.GetValue<int>());
        Assert.False(string.IsNullOrWhiteSpace(data["os"]!["name"]!.GetValue<string>()));
        Assert.StartsWith(".NET", data["api"]!["runtime"]!.GetValue<string>());
        Assert.Matches("^([0-9a-f]{8}|not known: .+)$", data["api"]!["builtFromCommit"]!.GetValue<string>());
        if (File.Exists("/proc/meminfo"))
        {
            Assert.True(data["memory"]!["totalGb"]!.GetValue<decimal>() > 0);
            Assert.NotNull(data["uptime"]!["upFor"]);
            Assert.NotNull(data["load"]!["oneMinute"]);
        }
        else
        {
            foreach (string part in new[] { "memory", "uptime", "load" })
                Assert.Equal("not readable: no /proc on this machine", data[part]!.GetValue<string>());
        }

        if (data["services"] is JsonArray units)
            Assert.Equal(DeskHost.Units.Select(u => u.Unit), units.Select(u => u!["unit"]!.GetValue<string>()));
        else
            Assert.StartsWith("not readable: ", data["services"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_the_desk_s_records_the_server_answer_says_what_is_not_known()
    {
        await using var host = await StartAsync();
        var data = (await host.JsonAsync("/api/data/server", await host.MakeTokenAsync()))["data"]!;

        Assert.StartsWith("not known: ", data["deploy"]!.GetValue<string>());
        Assert.StartsWith("not found: ", data["archive"]!.GetValue<string>());
        Assert.StartsWith("none: ", data["feeds"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_server_route_opens_to_the_data_token_alone_and_the_token_still_opens_no_admin_route()
    {
        await using var host = await StartAsync();
        string token = await host.MakeTokenAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/server", token)).Status);

        // As on every gateway route: an admin's, a trader's or the Service account's JWT, a phone token or nothing is refused, in words.
        foreach (string? other in new[] { host.Admin, Jwt(RunnerDesk.TraderId, "coderforchange", UserRoles.Trader), Jwt(99, "engine", UserRoles.Service), "ira_" + new string('a', 43), null })
        {
            var refused = await host.GetAsync("/api/data/server", other);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
            Assert.False(string.IsNullOrWhiteSpace(Error(refused.Body)));
        }

        // The data token on admin routes, the admin's own host report among them: 401, as with no credential.
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/api/System/host", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Post, "/probe/admin", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync("/api/Ira/data-tokens", token)).Status);

        // And the admin routes still answer an admin, and still refuse a trader.
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Post, "/probe/admin", host.Admin)).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/Ira/data-tokens", host.Admin)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Post, "/probe/admin", Jwt(RunnerDesk.TraderId, "coderforchange", UserRoles.Trader))).Status);

        // Logged like every gateway call.
        await using var db = _desk.Db();
        Assert.Contains(await db.ActivityLog.Where(a => a.Module == "ira-data").Select(a => a.Summary).ToListAsync(), s => s == "Ira data: server");
    }

    /// <summary>The API's secret settings by the names it reads them under (appsettings.json, the options classes), with test values.</summary>
    private static readonly Dictionary<string, string?> SecretSettings = new()
    {
        ["ConnectionStrings:TradingDb"] = "Host=db.internal.example;Port=5432;Database=algotrading;Username=desk;Password=pw-test-7f3a9c",
        ["ConnectionStrings:Redis"] = "cache.internal.example:6379,password=redis-test-51d2e8",
        ["Jwt:SecretKey"] = "jwt-test-signing-key-6b1f0e2d4c8a9b7f3e5d1c0a",
        ["Fyers:ClientId"] = "FYERS-TEST-CLIENT-ID",
        ["Fyers:SecretKey"] = "fyers-test-secret-0c9e",
        ["Telegram:BotToken"] = "123456789:telegram-test-bot-token-AAAA",
        ["Metrics:ScrapeToken"] = "metrics-test-scrape-token-77aa",
        ["Dhan:ApiKey"] = "dhan-test-api-key-3e4f",
        ["Dhan:ApiSecret"] = "dhan-test-api-secret-9a8b",
        ["Dhan:Pin"] = "246813",
        ["Angel:TotpSecret"] = "ANGELTESTTOTPSECRET",
    };

    /// <summary>The .env names those settings come from (.env.example).</summary>
    private static readonly string[] SecretEnvNames =
    [
        "POSTGRES_PASSWORD", "REDIS_PASSWORD", "JWT_SECRET_KEY", "FYERS_SECRET_KEY", "METRICS_SCRAPE_TOKEN", "ADMIN_PASSWORD",
        "ENGINE_SERVICE_PASSWORD", "ANGEL_API_KEY", "ANGEL_PIN", "ANGEL_TOTP_SECRET", "DHAN_API_KEY", "DHAN_API_SECRET", "DHAN_PIN",
        "DHAN_TOTP_SECRET", "TELEGRAM_BOT_TOKEN", "IRA_FEED_KEY",
    ];

    [Fact]
    public async Task The_server_answer_carries_no_setting_secret_address_or_machine_name()
    {
        await using var host = await StartAsync(SecretSettings);
        SeedDeskState();
        SeedFeeds();
        var answer = await host.GetAsync("/api/data/server", await host.MakeTokenAsync());
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        string body = answer.Body;

        // No field is named for a secret or an address.
        var forbidden = new System.Text.RegularExpressions.Regex(
            "(?i)(password|passwd|secret|token|apikey|api_key|connection|credential|totp|jwt|hostname|machine|address|^ips?$|url|environment|^env$|^pin$|key$)");
        Assert.All(PropertyNames(JsonNode.Parse(body)!), name => Assert.DoesNotMatch(forbidden, name));

        // No setting's value or name, no .env name, the feed's error text, the deploy record's machine field.
        foreach (var (name, value) in SecretSettings)
        {
            Assert.DoesNotContain(value!, body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(name, body, StringComparison.OrdinalIgnoreCase);
        }

        foreach (string name in SecretEnvNames.Concat(["ConnectionStrings", "SecretKey", "BotToken", "ScrapeToken", "TradingDb"]))
            Assert.DoesNotContain(name, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.1.2.3", body);
        Assert.DoesNotContain("feed-test-token", body);
        Assert.DoesNotContain("desk-host-example", body);

        // Nor the values of this process's own secret-looking environment variables, its machine name or its addresses.
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            if (e.Key is string key && System.Text.RegularExpressions.Regex.IsMatch(key, "(?i)(token|secret|password|key|connection)")
                && e.Value is string { Length: >= 8 } value)
                Assert.DoesNotContain(value, body);
        }

        // A name of three letters or so could be in any word; one of six or more is the machine's.
        if (Environment.MachineName.Length >= 6) Assert.DoesNotContain(Environment.MachineName, body, StringComparison.OrdinalIgnoreCase);
        foreach (var address in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                     .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                     .Where(a => !System.Net.IPAddress.IsLoopback(a.Address)))
            Assert.DoesNotContain(address.Address.ToString(), body);
        Assert.DoesNotMatch(@"(?<![\d.])((25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.])", body);
    }

    private static IEnumerable<string> PropertyNames(JsonNode node) => node switch
    {
        JsonObject o => o.SelectMany(p => new[] { p.Key }.Concat(p.Value is null ? [] : PropertyNames(p.Value))),
        JsonArray a => a.SelectMany(i => i is null ? [] : PropertyNames(i)),
        _ => [],
    };

    // ---------------------------------------------------------------- seeds

    /// <summary>
    /// What desk.sh leaves where the desk keeps its state, and in the repository's data/: the commit it deployed, the
    /// deploy history (that deploy, and a later one deferred), and the Drive archive's manifest. Made-up commits.
    /// </summary>
    private void SeedDeskState()
    {
        File.WriteAllText(Path.Combine(_state, DeskHost.DeployedShaFile), "0123456789abcdef0123456789abcdef01234567\n");
        Directory.CreateDirectory(Path.Combine(_state, "data"));
        File.WriteAllText(Path.Combine(_state, "data", "deploy-history.json"), """
            [
              { "startedUtc": "2026-12-03T04:00:00Z", "finishedUtc": "2026-12-03T04:00:05Z", "outcome": "skipped",
                "summary": "Deferred: the session is open", "fromCommit": "01234567", "toCommit": "fedcba98",
                "commits": ["fedcba98 Something newer"], "filesChanged": 3, "steps": [], "machine": "desk-host-example" },
              { "startedUtc": "2026-12-02T18:00:00Z", "finishedUtc": "2026-12-02T18:04:30Z", "outcome": "ok",
                "summary": "API rebuilt and restarted", "fromCommit": "aaaaaaa1", "toCommit": "01234567",
                "commits": ["01234567 Data gateway: the desk server's health", "aaaaaaa2 An older one"], "filesChanged": 12,
                "steps": [{ "name": "Pulled from GitHub", "status": "ok", "detail": "2 commit(s)" }], "machine": "desk-host-example" }
            ]
            """);
        File.WriteAllLines(Path.Combine(_state, ArchiveManifest.FileName),
        [
            """{"table": "live_ticks", "day": "2026-12-02", "verified": true, "archived_utc": "2026-12-03T00:31:00Z"}""",
            """{"table": "option_chain_snapshots", "day": "2026-12-01", "verified": false, "archived_utc": "2026-12-02T00:45:00Z"}""",
            """{"table": "option_chain_snapshots", "day": "2026-12-02", "verified": true, "archived_utc": "2026-12-03T00:45:00Z"}""",
        ]);
    }

    /// <summary>Feeds' heartbeats: Dhan beating now, FYERS stopped last evening with an error, TrueData a month ago.</summary>
    private void SeedFeeds()
    {
        using var db = _desk.Db();
        db.LiveIngestorStatuses.AddRange(
            new LiveIngestorStatus { SourceName = "python-dhan-feed", Status = "Running", LastHeartbeatUtc = Now.AddSeconds(-5), CurrentSubscribedSymbolsJson = """["NSE:NIFTY50-INDEX","NSE:NIFTYBANK-INDEX"]""" },
            new LiveIngestorStatus
            {
                SourceName = "python-fyers-feed", Status = "Disconnected", LastHeartbeatUtc = Now.AddHours(-20),
                LastError = "HTTPConnectionPool(host='10.1.2.3', port=5000): Max retries exceeded (token=feed-test-token)",
            },
            new LiveIngestorStatus { SourceName = "python-truedata-feed", Status = "Running", LastHeartbeatUtc = Now.AddDays(-30) });
        db.SaveChanges();
    }

    private void SeedNews()
    {
        using var db = _desk.Db();
        var published = IstTime.StartOfDayUtc(Today);
        db.DhanNewsItems.AddRange(
            News("Reliance Industries wins ₹500 crore order from ONGC", "The order is for offshore work.", "positive", "RELIANCE", Ist(Today, 10, 0), published),
            News("Infosys signs a deal with a European bank", "A five-year deal.", "positive", "INFY", Ist(Today, 11, 0), published),
            News("Reliance shares slip on a block deal", "About 1.2 crore shares changed hands.", "negative", "RELIANCE", Ist(Today, 11, 30), published),
            News("RBI keeps the repo rate unchanged", "The policy stance stays neutral.", "neutral", string.Empty, Ist(Today.AddDays(-3), 10, 0), published.AddDays(-3)),
            News("Reliance sets its AGM date", "The meeting is in January.", "neutral", "RELIANCE", Ist(Today.AddDays(-20), 10, 0), published.AddDays(-20)));
        db.SaveChanges();
    }

    private static DhanNewsItem News(string title, string summary, string sentiment, string symbol, DateTime seenUtc, DateTime publishedUtc) => new()
    {
        Title = title, Summary = summary, Sentiment = sentiment, Category = "COMPANIES", Symbol = symbol,
        StockName = symbol switch { "RELIANCE" => "Reliance Industries Ltd", "INFY" => "Infosys Ltd", _ => string.Empty },
        FirstSeenUtc = seenUtc, PublishedUtc = publishedUtc, PublishedText = IstTime.DateString(publishedUtc), DedupKey = Guid.NewGuid().ToString("N"),
    };

    private void SeedMovers()
    {
        using var db = _desk.Db();
        var at = Ist(Today, 11, 0);
        db.DhanMarketMovers.AddRange(
            Mover(at, "EQUITY PRICE_GAINERS", 1, "KAYNES", "EQUITY", 2940m, 8.6475m),
            Mover(at, "EQUITY PRICE_GAINERS", 2, "FORTIS", "EQUITY", 872.75m, 8.2816m),
            Mover(at, "OPTIDX HIGHEST_OI", 1, "NIFTY-Dec2026-25500-PE", "OPTIDX", 261m, -10.6m, 25500m, 1.8586m),
            Mover(at, "OPTIDX HIGHEST_OI", 2, "NIFTY-Dec2026-25000-PE", "OPTIDX", 118m, -17.19m, 25000m, 2.661m),
            Mover(at, "OPTIDX TOP_VOLUME", 1, "NIFTY-Dec2026-26000-CE", "OPTIDX", 272.85m, 0.59m, 26000m, 0.7328m),
            Mover(at, "OPTIDX TOP_VOLUME", 2, "NIFTY-Dec2026-25500-PE", "OPTIDX", 261m, -10.6m, 25500m, 1.8586m),
            Mover(Ist(Today, 10, 45), "EQUITY PRICE_GAINERS", 1, "TITAN", "EQUITY", 3500m, 4.1m));
        db.SaveChanges();
    }

    private static DhanMarketMover Mover(DateTime snapshotUtc, string query, int rank, string symbol, string instrument, decimal ltp, decimal change,
        decimal? strike = null, decimal? pcr = null) => new()
    {
        SnapshotUtc = snapshotUtc, FetchedUtc = snapshotUtc.AddSeconds(5), Query = query, Category = query.Split(' ')[1], Rank = rank,
        SecurityId = rank.ToString(System.Globalization.CultureInfo.InvariantCulture), ExchangeSegment = instrument == "EQUITY" ? "NSE_EQ" : "NSE_FNO",
        TradingSymbol = symbol, DisplayName = symbol, Instrument = instrument, Ltp = ltp, ChangePercent = change, Volume = 1_000_000,
        Expiry = instrument == "EQUITY" ? null : new DateOnly(2026, 12, 29), StrikePrice = strike ?? 0m,
        OpenInterest = instrument == "EQUITY" ? 0 : 7_500_000, OpenInterestChange = instrument == "EQUITY" ? 0 : 550_000,
        PutCallRatio = pcr ?? 0m, UnderlyingLtp = 25613.65m,
    };

    private void SeedCompanyInfo()
    {
        using var db = _desk.Db();
        db.DhanCompanyInfo.AddRange(
            Company(new DateOnly(2026, 11, 30), pe: 25.4m, marketCap: 1_890_000m, promoter: 50.1m, fii: 19.2m, dii: 18.5m),
            Company(new DateOnly(2026, 8, 31), pe: 24.2m, marketCap: 1_800_000m, promoter: 50.0m, fii: 20.0m, dii: 18.0m));
        db.SaveChanges();
    }

    private static DhanCompanyInfoSnapshot Company(DateOnly weekOf, decimal pe, decimal marketCap, decimal promoter, decimal fii, decimal dii) => new()
    {
        WeekOf = weekOf, TakenUtc = IstTime.StartOfDayUtc(weekOf.AddDays(5)).AddHours(3), Symbol = "RELIANCE", SecurityId = 2885,
        Sector = "Energy", Industry = "Refineries", PeRatio = pe, MarketCapCr = marketCap, PromoterHolding = promoter, FiiHolding = fii,
        DiiHolding = dii, PublicHolding = 100m - promoter - fii - dii, ReportingPeriod = "202609", RawJson = """{"data":{"CO":{}}}""",
    };

    /// <summary>NIFTY's 8 Dec chain, 25,500 to 26,500 every 50, captured at 10:00 and 11:00 IST on Thursday.</summary>
    private void SeedChain()
    {
        using var db = _desk.Db();
        foreach (var (capturedUtc, spot) in new[] { (Ist(Today, 10, 0), 25950m), (Ist(Today, 11, 0), 26010m) })
        {
            for (decimal strike = 25500m; strike <= 26500m; strike += 50m)
            {
                foreach (string side in new[] { "CE", "PE" })
                {
                    long oi = (long)(side == "CE" ? 100_000 + (strike - 25500m) * 100 : 200_000 - (strike - 25500m) * 100);
                    db.OptionChainSnapshots.Add(new OptionChainSnapshot
                    {
                        Underlying = "NIFTY", ExpiryDate = Expiry, StrikePrice = strike, OptionType = side,
                        Symbol = $"NSE:NIFTY26D08{strike:0}{side}", CapturedUtc = capturedUtc, SpotPrice = spot, SourceKey = "dhan",
                        LastTradedPrice = Math.Max(1m, side == "CE" ? spot - strike + 100m : strike - spot + 100m), PriceChange = 5m,
                        OpenInterest = oi, OpenInterestAtOpen = oi - 1_000, ImpliedVolatility = 12.5m, Delta = side == "CE" ? 0.5m : -0.5m,
                    });
                }
            }
        }
        db.SaveChanges();
    }

    /// <summary>NIFTY's daily candles 23 Nov–2 Dec, 2 Dec's 5-minute candles, and today's live 1-minute bars to 11:59.</summary>
    private void SeedPrices()
    {
        using var db = _desk.Db();
        db.Instruments.Add(new Instrument { Symbol = "NSE:NIFTY50-INDEX", Exchange = "NSE", Segment = "CM", InstrumentType = "INDEX", IsEnabled = true });
        int i = 0;
        for (var d = new DateOnly(2026, 11, 23); d <= new DateOnly(2026, 12, 2); d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            decimal close = 26000m + 10m * i++;
            db.Candles.Add(new Candle { Symbol = "NSE:NIFTY50-INDEX", Resolution = "D", TimeStampUtc = IstTime.StartOfDayUtc(d), Open = close - 20m, High = close + 30m, Low = close - 40m, Close = close, SourceKey = "fyers" });
        }

        var dec2 = new DateOnly(2026, 12, 2);
        for (int k = 0; k < 75; k++)
        {
            decimal close = 26050m + k;
            db.Candles.Add(new Candle { Symbol = "NSE:NIFTY50-INDEX", Resolution = "5", TimeStampUtc = Ist(dec2, 9, 15).AddMinutes(5 * k), Open = close - 1m, High = close + 2m, Low = close - 2m, Close = close, SourceKey = "live" });
        }

        for (int m = 0; m < 165; m++)
        {
            decimal close = 26100m + m;
            db.LiveBars.Add(new LiveBar { Symbol = "NSE:NIFTY50-INDEX", Resolution = "1m", BarStartUtc = Ist(Today, 9, 15).AddMinutes(m), Open = close, High = close + 1m, Low = close - 1m, Close = close, UpdatedUtc = Now });
        }
        db.SaveChanges();
    }

    private void SeedRuns()
    {
        using var db = _desk.Db();
        var today = Run(RunnerDesk.TraderId, "Ghost", Ist(Today, 9, 20));
        var yesterday = Run(RunnerDesk.AdminId, "TrendRider", Ist(Today.AddDays(-1), 9, 20));
        db.SimulationRuns.AddRange(today, yesterday);
        db.SaveChanges();
        db.PaperPositions.AddRange(
            Leg(today.Id, "Ghost", Ist(Today, 9, 21), Ist(Today, 10, 0), 1500m),
            Leg(yesterday.Id, "TrendRider", Ist(Today.AddDays(-1), 9, 21), Ist(Today.AddDays(-1), 11, 0), -500m));
        db.SaveChanges();
    }

    private static SimulationRun Run(long userId, string strategy, DateTime startedUtc) => new()
    {
        UserId = userId, Mode = StrategyRunControl.LivePaperMode, Status = "Stopped", StrategyName = strategy, Symbol = "NSE:NIFTY50-INDEX",
        ParametersJson = """{"underlying":"NIFTY"}""", CreatedUtc = startedUtc, StartedUtc = startedUtc, CompletedUtc = startedUtc.AddHours(2),
    };

    private static PaperPosition Leg(long runId, string strategy, DateTime openedUtc, DateTime closedUtc, decimal realized) => new()
    {
        SimulationRunId = runId, StrategyName = strategy, GroupId = "G1", Symbol = "NSE:NIFTY26DEC26000CE", Direction = "LONG", Quantity = 65,
        AveragePrice = 120m, LastMarkPrice = 120m + realized / 65m, RealizedPnl = realized, Status = "Closed", OpenedUtc = openedUtc, ClosedUtc = closedUtc,
        UpdatedUtc = closedUtc,
    };

    // ---------------------------------------------------------------- the host

    private static readonly SymmetricSecurityKey Key = new(Encoding.UTF8.GetBytes("data-gateway-tests-signing-key-0123456789-abcdef"));

    private static DateTime Ist(DateOnly day, int hour, int minute) => DhanTestKit.Ist(day, hour, minute);

    private static string Jwt(long id, string name, string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        claims:
        [
            new Claim(JwtRegisteredClaimNames.Sub, id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim(JwtRegisteredClaimNames.UniqueName, name),
            new Claim(ClaimTypes.Role, role),
        ],
        expires: DateTime.UtcNow.AddHours(1),
        signingCredentials: new SigningCredentials(Key, SecurityAlgorithms.HmacSha256)));

    private static string Error(string body) => JsonNode.Parse(body)!["error"]!.GetValue<string>();

    private static List<string> Titles(JsonNode answer) => answer["items"]!.AsArray().Select(i => i!["title"]!.GetValue<string>()).ToList();

    private async Task<GatewayHost> StartAsync(IDictionary<string, string?>? settings = null)
    {
        using (var db = _desk.Db())
        {
            db.Instruments.AddRange(
                new Instrument { Symbol = "NSE:NIFTYBANK-INDEX", Exchange = "NSE", Segment = "CM", InstrumentType = "INDEX", IsEnabled = true },
                new Instrument { Symbol = "NSE:RELIANCE-EQ", Exchange = "NSE", Segment = "CM", InstrumentType = "EQ", IsEnabled = true },
                new Instrument { Symbol = "NSE:INFY-EQ", Exchange = "NSE", Segment = "CM", InstrumentType = "EQ", IsEnabled = true });
            if (!db.Instruments.Any(x => x.Symbol == "NSE:NIFTY50-INDEX"))
                db.Instruments.Add(new Instrument { Symbol = "NSE:NIFTY50-INDEX", Exchange = "NSE", Segment = "CM", InstrumentType = "INDEX", IsEnabled = true });
            db.SaveChanges();
        }

        return await GatewayHost.StartAsync(_desk, _clock, _options, new DeskHost(_state, [_state], NullLogger<DeskHost>.Instance), settings);
    }

    /// <summary>
    /// The gateway, its token admin and a few probe endpoints in an in-process host with the API's own policies and
    /// schemes: the console's JWT as the default (leaving phone and data tokens alone, as Program.cs does), the phone
    /// token's and the data token's schemes beside it, and the activity log behind authorization.
    /// </summary>
    private sealed class GatewayHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private GatewayHost(WebApplication app, LogSink logs, DhanTestKit.Transport dhan)
        {
            _app = app;
            _client = app.GetTestClient();
            Logs = logs;
            Dhan = dhan;
        }

        public LogSink Logs { get; }

        public DhanTestKit.Transport Dhan { get; }

        public string Admin { get; } = Jwt(RunnerDesk.AdminId, "admin", UserRoles.Admin);

        public static async Task<GatewayHost> StartAsync(RunnerDesk desk, TimeProvider clock, DataGatewayOptions options, DeskHost deskHost,
            IDictionary<string, string?>? settings)
        {
            var logs = new LogSink();
            var dhan = new DhanTestKit.Transport(_ => (HttpStatusCode.OK, TechnicalAnswer));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
            if (settings is not null) builder.Configuration.AddInMemoryCollection(settings);
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(logs);
            builder.Services.AddControllers()
                .AddApplicationPart(typeof(DataGatewayController).Assembly)
                .AddApplicationPart(typeof(GatewayHost).Assembly)
                .ConfigureApplicationPartManager(parts =>
                {
                    foreach (var provider in parts.FeatureProviders.OfType<ControllerFeatureProvider>().ToList()) parts.FeatureProviders.Remove(provider);
                    parts.FeatureProviders.Add(new OnlyThese());
                });
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(o =>
                {
                    o.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = false,
                        ValidateAudience = false,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = Key,
                    };
                    o.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = c =>
                        {
                            if (IraPhoneAuthentication.CarriesPhoneToken(c.Request) || IraDataAuthentication.CarriesDataToken(c.Request)) c.NoResult();
                            return Task.CompletedTask;
                        },
                    };
                })
                .AddIraPhoneTokens()
                .AddIraDataTokens();
            builder.Services.AddAuthorizationBuilder().AddPlatformPolicies();

            builder.Services.AddDataGateway(builder.Configuration);
            builder.Services.AddSingleton<IOptionsMonitor<DataGatewayOptions>>(new Monitor<DataGatewayOptions>(options));
            builder.Services.AddSingleton<IOptions<DataGatewayOptions>>(Microsoft.Extensions.Options.Options.Create(options));
            builder.Services.AddSingleton(deskHost);
            builder.Services.AddSingleton(clock);
            builder.Services.AddMemoryCache();
            builder.Services.AddScoped(_ => desk.Db());
            builder.Services.AddScoped(sp => new OptionChainService(sp.GetRequiredService<TradingDbContext>()));
            builder.Services.AddScoped(sp => History(sp.GetRequiredService<TradingDbContext>(), desk));
            builder.Services.AddScoped(sp =>
            {
                var db = sp.GetRequiredService<TradingDbContext>();
                var lots = new PositionGreeksTests.FixedLots(65);
                return new RunPnl(db, lots, new RunCharges(db, lots));
            });
            builder.Services.AddSingleton<IMarketSessionService>(new MarketSessionService(new MarketIntelligenceTestKit.Calendar()));
            builder.Services.AddSingleton<ILotSizeResolver>(new PositionGreeksTests.FixedLots(65));
            builder.Services.AddSingleton<IRiskLimitsStore>(new DeskLimits());
            builder.Services.AddScoped<IRiskManagementService>(sp => new RiskManagementService(sp.GetRequiredService<TradingDbContext>(),
                sp.GetRequiredService<IRiskLimitsStore>(), sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILotSizeResolver>(), clock));
            builder.Services.AddScoped(sp => Today(sp.GetRequiredService<TradingDbContext>(), sp.GetRequiredService<LiveRunHistoryBuilder>(),
                sp.GetRequiredService<IMarketSessionService>(), clock));
            builder.Services.AddSingleton(new DhanTechnicalReader(DhanTestKit.ApiOver(dhan),
                new DhanTestKit.Mapper(new() { ["NSE:RELIANCE-EQ"] = "NSE_EQ:2885:EQUITY" }), new DhanTechnicalCache(clock), new DhanTestKit.SettingsMonitor(new DhanSettings())));

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseMiddleware<ActivityLogMiddleware>();
            app.MapControllers();
            await app.StartAsync();
            return new GatewayHost(app, logs, dhan);
        }

        /// <summary>The console's Today page over the same store, history and clock: what the desk endpoints must agree with.</summary>
        public static TodayBuilder Today(TradingDbContext db, LiveRunHistoryBuilder history, IMarketSessionService sessions, TimeProvider clock) =>
            new(db, history, sessions, new AiSettingsStore(db), RecapClockTests.Inert<IWebHostEnvironment>.Create(), clock);

        public static LiveRunHistoryBuilder History(TradingDbContext db, RunnerDesk desk)
        {
            var lots = new PositionGreeksTests.FixedLots(65);
            var charges = new RunCharges(db, lots);
            return new LiveRunHistoryBuilder(db, desk.Registry, desk.Catalog, lots, charges, new RunPnl(db, lots, charges));
        }

        /// <summary>A data token made through the console's endpoint, by the admin; all scopes unless <paramref name="scopes"/> are given.</summary>
        public async Task<string> MakeTokenAsync(int? expiresInDays = null, string[]? scopes = null, string label = "Ira server")
        {
            var made = await SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", Admin, new { label, expiresInDays, scopes });
            Assert.Equal(HttpStatusCode.OK, made.Status);
            return JsonNode.Parse(made.Body)!["token"]!.GetValue<string>();
        }

        public Task<(HttpStatusCode Status, string Body, HttpResponseHeaders Headers)> GetAsync(string path, string? bearer) => SendAsync(HttpMethod.Get, path, bearer);

        /// <summary>A gateway answer that must be a 200, as JSON.</summary>
        public async Task<JsonNode> JsonAsync(string path, string bearer)
        {
            var answer = await GetAsync(path, bearer);
            Assert.True(answer.Status == HttpStatusCode.OK, $"{path}: {(int)answer.Status} {answer.Body}");
            return JsonNode.Parse(answer.Body)!;
        }

        public async Task<(HttpStatusCode Status, string Body, HttpResponseHeaders Headers)> SendAsync(HttpMethod method, string path, string? bearer, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await _client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }

        private sealed class OnlyThese : ControllerFeatureProvider
        {
            protected override bool IsController(TypeInfo typeInfo) =>
                typeInfo.AsType() == typeof(DataGatewayController)
                || typeInfo.AsType() == typeof(IraDataTokensController)
                || typeInfo.AsType() == typeof(SystemController)
                || typeInfo.AsType() == typeof(ProbeController);
        }
    }

    /// <summary>Dhan's Technical Data answer for RELIANCE, daily, in the shape it really has.</summary>
    private const string TechnicalAnswer = """
        {"securityId":"2885","timeframe":"D","data":{"SMA":[{"period":20,"value":1301.25,"action":"Bullish"}],"RSI":{"value":62.45,"action":"Neutral"}}}
        """;

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class LogSink : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Writer(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Writer(LogSink sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (sink.Entries) sink.Entries.Add((category, logLevel, formatter(state, exception)));
            }
        }
    }
}

/// <summary>Endpoints of every other kind, for the data token to be refused by.</summary>
[ApiController]
[Route("probe")]
public sealed class ProbeController : ControllerBase
{
    [Authorize]
    [HttpGet("signed-in")]
    public IActionResult SignedIn() => Ok();

    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("admin")]
    public IActionResult Admin() => Ok();

    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    [HttpGet("service")]
    public IActionResult Service() => Ok();

    [Authorize(Policy = AuthorizationPolicies.IraPhone)]
    [HttpPost("phone")]
    public IActionResult Phone() => Ok();
}
