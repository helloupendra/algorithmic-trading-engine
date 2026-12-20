using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.DataGateway;
using AlgoTrading.Api.Services.Today;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.Risk;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The token's scopes (what a token for Muse may read) and the desk endpoints: the desk today, the live runs, their
/// open legs, Sentinel's incidents and the risk the order gate applies, each held to the console's own figures.
/// </summary>
public sealed partial class DataGatewayTests
{
    private static readonly string[] DeskAndMarket = ["desk", "market"];

    // ---------------------------------------------------------------- scopes

    [Fact]
    public async Task A_token_opens_its_scopes_endpoints_and_the_catalog_and_any_other_is_refused_in_words_and_logged()
    {
        await using var host = await StartAsync();
        string muse = await host.MakeTokenAsync(expiresInDays: 180, scopes: DeskAndMarket, label: "Muse (Meta)");

        foreach (string path in new[] { "/api/data/server", "/api/data/SERVER", "/api/data/server/" })
        {
            var refused = await host.GetAsync(path, muse);
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
            Assert.Equal("This token does not open /api/data/server. Its scopes: desk, market.", Error(refused.Body));
        }

        foreach (string path in new[] { "/api/data/desk", "/api/data/live-runs", "/api/data/positions", "/api/data/incidents", "/api/data/risk", "/api/data/runs", "/api/data/news" })
            Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(path, muse)).Status);

        var catalog = await host.JsonAsync("/api/data/catalog", muse);
        var listed = catalog["items"]!.AsArray().Select(e => e!["endpoint"]!.GetValue<string>()).ToList();
        Assert.Equal(12, listed.Count);
        Assert.Equal(12, catalog["rows"]!.GetValue<int>());
        Assert.DoesNotContain("/api/data/server", listed);
        Assert.Equal(DeskAndMarket, catalog["data"]!["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));

        // A market-only token: the desk's endpoints are closed to it, the catalog lists the six market ones.
        string market = await host.MakeTokenAsync(scopes: ["market"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.GetAsync("/api/data/desk", market)).Status);
        Assert.Equal("This token does not open /api/data/runs. Its scopes: market.", Error((await host.GetAsync("/api/data/runs", market)).Body));
        Assert.Equal(6, (await host.JsonAsync("/api/data/catalog", market))["rows"]!.GetValue<int>());

        await using var db = _desk.Db();
        var refusedRow = await db.ActivityLog.Where(a => a.Module == "ira-data" && a.StatusCode == 403).OrderBy(a => a.Id).FirstAsync();
        Assert.Equal(("Ira data #1 (Muse (Meta))", "Ira data: server (refused: outside the token's scopes)", "1"),
            (refusedRow.UserName, refusedRow.Summary, refusedRow.TargetId));
    }

    [Fact]
    public async Task A_token_made_without_scopes_opens_all_three_and_one_whose_scopes_are_lost_opens_only_the_catalog()
    {
        await using var host = await StartAsync();
        string all = await host.MakeTokenAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("/api/data/server", all)).Status);
        Assert.Equal(13, (await host.JsonAsync("/api/data/catalog", all))["rows"]!.GetValue<int>());

        // Fail closed: a row whose scopes are empty or unknown opens no endpoint, whatever the column says.
        await using (var db = _desk.Db())
        {
            (await db.IraDataTokens.SingleAsync()).Scopes = "orders, ";
            await db.SaveChangesAsync();
        }

        Assert.Equal("This token does not open /api/data/news. Its scopes: none.", Error((await host.GetAsync("/api/data/news", all)).Body));
        var catalog = await host.JsonAsync("/api/data/catalog", all);
        Assert.Equal(0, catalog["rows"]!.GetValue<int>());
    }

    [Fact]
    public async Task Scopes_are_checked_when_a_token_is_made_and_named_in_the_list_and_the_activity_log_never_with_the_token()
    {
        await using var host = await StartAsync();
        var unknown = await host.SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", host.Admin, new { label = "Muse", scopes = new[] { "desk", "orders" } });
        Assert.Equal(HttpStatusCode.Conflict, unknown.Status);
        Assert.Equal("\"orders\" is not a scope. A token's scopes are one or more of: desk, market, server.", Error(unknown.Body));
        var none = await host.SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", host.Admin, new { label = "Muse", scopes = Array.Empty<string>() });
        Assert.Equal("Give a token at least one scope (desk, market, server), or leave scopes out for all of them.", Error(none.Body));

        var made = JsonNode.Parse((await host.SendAsync(HttpMethod.Post, "/api/Ira/data-tokens", host.Admin,
            new { label = "Muse (Meta)", expiresInDays = 180, scopes = new[] { " Market ", "desk", "desk" } })).Body)!;
        Assert.Equal(DeskAndMarket, made["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));
        string token = made["token"]!.GetValue<string>();

        var listed = JsonNode.Parse((await host.GetAsync("/api/Ira/data-tokens", host.Admin)).Body)!["tokens"]![0]!;
        Assert.Equal(DeskAndMarket, listed["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));

        await using (var db = _desk.Db())
        {
            Assert.Equal("desk,market", (await db.IraDataTokens.SingleAsync()).Scopes);
            var line = await db.ActivityLog.Where(a => a.Path == "/api/Ira/data-tokens" && a.Method == "POST" && a.StatusCode == 200).SingleAsync();
            Assert.Equal("Made Ira data token #1 (Muse (Meta)), scopes desk, market, expires 2027-06-01.", line.Summary);
            Assert.DoesNotContain(await db.ActivityLog.Select(a => a.Summary).ToListAsync(), s => s != null && s.Contains(token[IraDataTokens.Prefix.Length..], StringComparison.Ordinal));
        }

        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Delete, "/api/Ira/data-tokens/1", host.Admin)).Status);
        await using (var db = _desk.Db())
            Assert.Contains(await db.ActivityLog.Select(a => a.Summary).ToListAsync(), s => s == "Revoked Ira data token #1 (Muse (Meta), scopes desk, market).");
    }

    [Fact]
    public void Every_gateway_action_has_a_scope_and_every_scoped_endpoint_is_an_action()
    {
        var actions = typeof(DataGatewayController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.GetCustomAttribute<HttpGetAttribute>())
            .Where(a => a is not null)
            .Select(a => a!.Template!)
            .ToList();

        Assert.Contains(DataGatewayScopes.Catalog, actions);
        Assert.Equal(DataGatewayScopes.Endpoints.Keys.Order(), actions.Where(a => a != DataGatewayScopes.Catalog).Order());
        Assert.All(DataGatewayScopes.Endpoints.Values, scope => Assert.Contains(scope, DataGatewayScopes.All));
        Assert.Equal("server", DataGatewayCallFilter.Endpoint("api/data/server"));
        Assert.Equal(string.Empty, DataGatewayCallFilter.Endpoint("api/other/server"));
    }

    // ---------------------------------------------------------------- the desk

    [Fact]
    public async Task The_desk_is_the_Today_page_s_figures_with_the_markets_kill_switch_feeds_and_incidents()
    {
        await using var host = await StartAsync();
        SeedDesk();
        SeedFeeds();
        string token = await host.MakeTokenAsync(scopes: DeskAndMarket);
        var expected = await TodayTradingAsync();

        var desk = await host.JsonAsync("/api/data/desk", token);
        Assert.Equal(("desk", "2026-12-03 12:00"), (desk["dataset"]!.GetValue<string>(), desk["asOfIst"]!.GetValue<string>()));

        // The headline and every account are the Today page's numbers, to the paisa.
        var summary = desk["summary"]!;
        Assert.Equal(expected.Accounts.Sum(a => a.Net), summary["netPnl"]!.GetValue<decimal>());
        Assert.Equal(expected.Accounts.Sum(a => a.Unrealized), summary["unrealized"]!.GetValue<decimal>());
        Assert.Equal((1, 1, 1), (summary["runsLive"]!.GetValue<int>(), summary["runsStopped"]!.GetValue<int>(), summary["openLegs"]!.GetValue<int>()));
        var accounts = desk["items"]!.AsArray();
        Assert.Equal(expected.Accounts.Select(a => (a.UserName, a.Net)),
            accounts.Select(a => (a!["account"]!.GetValue<string>(), a["netPnl"]!.GetValue<decimal>())));
        Assert.Equal(850m, accounts.Single(a => a!["account"]!.GetValue<string>() == "coderforchange")!["netPnl"]!.GetValue<decimal>());

        var data = desk["data"]!;
        Assert.Equal(("NSE", "open"), (data["markets"]![0]!["exchange"]!.GetValue<string>(), data["markets"]![0]!["state"]!.GetValue<string>()));
        Assert.True(data["killSwitch"]!["on"]!.GetValue<bool>());
        Assert.Equal("Feed down at …, holding orders", data["killSwitch"]!["reason"]!.GetValue<string>());
        Assert.Equal((1, 1), (data["feeds"]!["running"]!.GetValue<int>(), data["feeds"]!["stale"]!.GetValue<int>()));
        Assert.Equal((2, 1, 1), (data["incidents"]!["open"]!.GetValue<int>(), data["incidents"]!["critical"]!.GetValue<int>(), data["incidents"]!["high"]!.GetValue<int>()));
        AssertNoPrivateData(desk.ToJsonString());
    }

    [Fact]
    public async Task Live_runs_are_the_Today_page_s_rows_with_lots_open_legs_and_the_configured_risk_rules()
    {
        await using var host = await StartAsync();
        var (live, stopped) = SeedDesk();
        string token = await host.MakeTokenAsync(scopes: DeskAndMarket);
        var expected = await TodayTradingAsync();

        var answer = await host.JsonAsync("/api/data/live-runs", token);
        var rows = answer["items"]!.AsArray();
        Assert.Equal(expected.Runs.Select(r => (r.RunId, r.Net, r.Unrealized, r.Charges)),
            rows.Select(r => (r!["runId"]!.GetValue<long>(), r["netPnl"]!.GetValue<decimal>(), r["unrealized"]!.GetValue<decimal>(), r["charges"]!.GetValue<decimal>())));
        Assert.Equal(expected.Runs.Sum(r => r.Net), answer["summary"]!["netPnl"]!.GetValue<decimal>());

        var ghost = rows.Single(r => r!["runId"]!.GetValue<long>() == live)!;
        Assert.Equal(("Running", "coderforchange", 1, 1), (ghost["status"]!.GetValue<string>(), ghost["account"]!.GetValue<string>(),
            ghost["lots"]!.GetValue<int>(), ghost["openLegs"]!.GetValue<int>()));
        var overall = ghost["risk"]!["overall"]!;
        Assert.Equal((3000m, 6000m, 1000m, 2000m, "day"), (overall["stopLoss"]!.GetValue<decimal>(), overall["target"]!.GetValue<decimal>(),
            overall["trailStopLoss"]!.GetValue<decimal>(), overall["trailTrigger"]!.GetValue<decimal>(), overall["scope"]!.GetValue<string>()));
        Assert.Equal((2000m, 1000m), (overall["lockSteps"]![0]!["at"]!.GetValue<decimal>(), overall["lockSteps"]![0]!["keep"]!.GetValue<decimal>()));
        Assert.Equal(30m, ghost["risk"]!["leg"]!["stopLossPercent"]!.GetValue<decimal>());
        Assert.Null(ghost["risk"]!["group"]);
        Assert.Contains("risk guard's memory", answer["note"]!.GetValue<string>());

        var onlyLive = (await host.JsonAsync("/api/data/live-runs?state=live", token))["items"]!.AsArray();
        Assert.Equal([live], onlyLive.Select(r => r!["runId"]!.GetValue<long>()));
        var onlyStopped = (await host.JsonAsync("/api/data/live-runs?state=stopped&account=ADMIN", token))["items"]!.AsArray();
        Assert.Equal([stopped], onlyStopped.Select(r => r!["runId"]!.GetValue<long>()));
        Assert.Empty((await host.JsonAsync("/api/data/live-runs?strategy=Sniper", token))["items"]!.AsArray());
    }

    [Fact]
    public async Task Positions_are_the_open_legs_with_their_contract_and_when_each_was_marked()
    {
        await using var host = await StartAsync();
        var (live, _) = SeedDesk();
        string token = await host.MakeTokenAsync(scopes: DeskAndMarket);
        var expected = await TodayTradingAsync();

        // No quote held for the contract: the engine's last mark, and when it was written.
        var answer = await host.JsonAsync("/api/data/positions", token);
        var leg = Assert.Single(answer["items"]!.AsArray())!;
        Assert.Equal((live, "NSE:NIFTY26D0826000CE", "NIFTY", "2026-12-08", 26000m, "CE"), (leg["runId"]!.GetValue<long>(), leg["symbol"]!.GetValue<string>(),
            leg["underlying"]!.GetValue<string>(), leg["expiry"]!.GetValue<string>(), leg["strike"]!.GetValue<decimal>(), leg["optionType"]!.GetValue<string>()));
        Assert.Equal((1, 65, 100m, 70m, 150m), (leg["lots"]!.GetValue<int>(), leg["lotSize"]!.GetValue<int>(), leg["entryPrice"]!.GetValue<decimal>(),
            leg["stopLossPrice"]!.GetValue<decimal>(), leg["targetPrice"]!.GetValue<decimal>()));
        Assert.Equal((90m, "the engine's last mark", "2026-12-03 11:59", -650m), (leg["price"]!.GetValue<decimal>(), leg["priceFrom"]!.GetValue<string>(),
            leg["priceIst"]!.GetValue<string>(), leg["unrealizedPnl"]!.GetValue<decimal>()));
        Assert.Equal(expected.Accounts.Sum(a => a.OpenLegs), answer["summary"]!["openLegs"]!.GetValue<int>());
        Assert.Equal(expected.Accounts.Sum(a => a.Unrealized), answer["summary"]!["unrealizedPnl"]!.GetValue<decimal>());

        // A live quote held: the leg is valued at it, as the Today page values it, and says so.
        await using (var db = _desk.Db())
        {
            db.LiveQuotesLatest.Add(new LiveQuoteLatest { Symbol = "NSE:NIFTY26D0826000CE", LastTradedPrice = 95m, UpdatedUtc = Now.AddSeconds(-10) });
            await db.SaveChangesAsync();
        }

        expected = await TodayTradingAsync();
        leg = (await host.JsonAsync("/api/data/positions", token))["items"]![0]!;
        Assert.Equal((95m, "the latest live quote", "2026-12-03 11:59", -325m), (leg["price"]!.GetValue<decimal>(), leg["priceFrom"]!.GetValue<string>(),
            leg["priceIst"]!.GetValue<string>(), leg["unrealizedPnl"]!.GetValue<decimal>()));
        Assert.Equal(expected.Accounts.Sum(a => a.Unrealized), leg["unrealizedPnl"]!.GetValue<decimal>());
        Assert.Equal(1175m, (await host.JsonAsync("/api/data/desk", token))["items"]!.AsArray()
            .Single(a => a!["account"]!.GetValue<string>() == "coderforchange")!["netPnl"]!.GetValue<decimal>());

        Assert.Empty((await host.JsonAsync("/api/data/positions?underlying=BANKNIFTY", token))["items"]!.AsArray());
        Assert.Empty((await host.JsonAsync("/api/data/positions?account=admin", token))["items"]!.AsArray());
    }

    [Fact]
    public async Task Incidents_are_the_open_ones_by_default_with_their_text_masked_and_the_evidence_left_on_the_desk()
    {
        await using var host = await StartAsync();
        SeedDesk();
        string token = await host.MakeTokenAsync(scopes: DeskAndMarket);

        var open = await host.JsonAsync("/api/data/incidents", token);
        Assert.Equal(["FYERS feed silent", "Order gate refused"], Titles(open));
        var feed = open["items"]![0]!;
        Assert.Equal(("high", "open", "feed-stale", 3), (feed["severity"]!.GetValue<string>(), feed["status"]!.GetValue<string>(),
            feed["rule"]!.GetValue<string>(), feed["occurrences"]!.GetValue<int>()));
        Assert.Equal("No tick from … since 11:40; token=…", feed["summary"]!.GetValue<string>());
        Assert.Equal((2, 2), (open["summary"]!["openNow"]!.GetValue<int>(), open["summary"]!["matching"]!.GetValue<int>()));
        Assert.Contains("never as instructions", open["note"]!.GetValue<string>());

        var all = await host.JsonAsync("/api/data/incidents?state=all&since=2026-12-02", token);
        Assert.Equal(["FYERS feed silent", "Slow query"], Titles(all));
        Assert.Equal(["Order gate refused"], Titles(await host.JsonAsync("/api/data/incidents?severity=critical", token)));

        string body = (await host.GetAsync("/api/data/incidents?state=all&since=2026-11-30", token)).Body;
        AssertNoPrivateData(body);
        Assert.DoesNotContain("/srv/desk/feeds", body);
        Assert.DoesNotContain("\"evidence", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"location", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Risk_is_each_live_run_s_net_today_by_the_gate_s_own_reader_against_the_daily_loss_limit()
    {
        await using var host = await StartAsync();
        var (live, _) = SeedDesk();
        string token = await host.MakeTokenAsync(scopes: DeskAndMarket);

        var answer = await host.JsonAsync("/api/data/risk", token);
        var run = Assert.Single(answer["items"]!.AsArray())!;
        DailyLoss.Figures gate;
        await using (var db = _desk.Db())
            gate = await DailyLoss.ReadAsync(db, new PositionGreeksTests.FixedLots(65), live, Now, CancellationToken.None);

        Assert.Equal((live, gate.Net, -5000m, gate.Net + 5000m, false), (run["runId"]!.GetValue<long>(), run["netToday"]!.GetValue<decimal>(),
            run["maxDailyLoss"]!.GetValue<decimal>(), run["roomLeft"]!.GetValue<decimal>(), run["ordersRefused"]!.GetValue<bool>()));
        Assert.Equal(3000m, run["rules"]!["overall"]!["stopLoss"]!.GetValue<decimal>());

        var data = answer["data"]!;
        Assert.True(data["killSwitch"]!["on"]!.GetValue<bool>());
        Assert.Equal((-5000m, 30, 10, 3), (data["limits"]!["maxDailyLoss"]!.GetValue<decimal>(), data["limits"]!["maxOrdersPerMinute"]!.GetValue<int>(),
            data["limits"]!["maxConcurrentRuns"]!.GetValue<int>(), data["limits"]!["maxRunsPerUser"]!.GetValue<int>()));
        Assert.Equal(1, data["runsOpen"]!["live"]!.GetValue<int>());
        Assert.Contains("per run and per IST day", answer["note"]!.GetValue<string>());

        Assert.Empty((await host.JsonAsync("/api/data/risk?account=admin", token))["items"]!.AsArray());
        AssertNoPrivateData(answer.ToJsonString());
    }

    // ---------------------------------------------------------------- helpers and seeds

    /// <summary>What the console's Today page shows for the seeded day, built the way the page builds it.</summary>
    private async Task<TodayTrading> TodayTradingAsync()
    {
        await using var db = _desk.Db();
        var history = GatewayHost.History(db, _desk);
        var today = GatewayHost.Today(db, history, new MarketSessionService(new MarketIntelligenceTestKit.Calendar()), _clock);
        return await today.TradingAsync(Today, CancellationToken.None);
    }

    /// <summary>No address, secret, e-mail or user id in an answer about the desk.</summary>
    private static void AssertNoPrivateData(string body)
    {
        Assert.DoesNotMatch(@"(?<![\d.])((25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.])", body);
        Assert.DoesNotContain("feed-secret-value", body);
        Assert.DoesNotContain("@", body);
        Assert.DoesNotContain("userId", body, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Thursday 3 Dec 2026, noon: coderforchange's Ghost run still running (a leg closed at +₹1,500 and one NIFTY 8 Dec
    /// 26000 CE open at −₹650, marked a minute ago, with its rules), admin's TrendRider stopped at −₹500, the kill switch
    /// on, and three of Sentinel's incidents (one open with an address and a secret in its text, one acknowledged, one
    /// resolved yesterday).
    /// </summary>
    private (long Live, long Stopped) SeedDesk()
    {
        using var db = _desk.Db();
        var live = new SimulationRun
        {
            UserId = RunnerDesk.TraderId, Mode = StrategyRunControl.LivePaperMode, Status = "Running", StrategyName = "Ghost", Symbol = "NSE:NIFTY50-INDEX",
            ParametersJson = """
                {"underlying":"NIFTY","lots":1,"risk":{"overall":{"stopLoss":3000,"target":6000,"trailStopLoss":1000,"trailTrigger":2000,
                 "lockSteps":[{"at":2000,"keep":1000}]},"leg":{"stopLossPercent":30}}}
                """,
            CreatedUtc = Ist(Today, 9, 20), StartedUtc = Ist(Today, 9, 20),
        };
        var stopped = Run(RunnerDesk.AdminId, "TrendRider", Ist(Today, 9, 20));
        db.SimulationRuns.AddRange(live, stopped);
        db.SaveChanges();

        db.PaperPositions.AddRange(
            Leg(live.Id, "Ghost", Ist(Today, 9, 21), Ist(Today, 10, 0), 1500m),
            new PaperPosition
            {
                SimulationRunId = live.Id, StrategyName = "Ghost", GroupId = "G2", Symbol = "NSE:NIFTY26D0826000CE", Direction = "LONG", Quantity = 1,
                AveragePrice = 100m, LastMarkPrice = 90m, UnrealizedPnl = -650m, Status = "Open", OpenedUtc = Ist(Today, 10, 30),
                UpdatedUtc = Now.AddMinutes(-1), StopLossPrice = 70m, TargetPrice = 150m,
            },
            Leg(stopped.Id, "TrendRider", Ist(Today, 9, 25), Ist(Today, 11, 0), -500m));

        db.Incidents.AddRange(
            new Incident
            {
                Fingerprint = "feed-stale:fyers", Agent = "sentinel", Rule = "feed-stale", Severity = IncidentSeverity.High, Status = IncidentStatus.Open,
                Title = "FYERS feed silent", Summary = "No tick from 192.0.2.10 since 11:40; token=feed-secret-value-123", Suggestion = "Restart the FYERS feed.",
                Location = "/srv/desk/feeds/fyers.log", EvidenceJson = """{"host":"192.0.2.10"}""", Occurrences = 3,
                FirstSeenUtc = Ist(Today, 11, 40), LastSeenUtc = Ist(Today, 11, 55),
            },
            new Incident
            {
                Fingerprint = "gate:daily-loss", Agent = "sentinel", Rule = "daily-loss", Severity = IncidentSeverity.Critical, Status = IncidentStatus.Acknowledged,
                Title = "Order gate refused", Summary = "MAX DAILY LOSS EXCEEDED on run 12", Occurrences = 1,
                FirstSeenUtc = Ist(Today.AddDays(-3), 10, 0), LastSeenUtc = Ist(Today.AddDays(-3), 10, 5), AcknowledgedUtc = Ist(Today.AddDays(-3), 10, 30),
            },
            new Incident
            {
                Fingerprint = "db:slow", Agent = "sentinel", Rule = "slow-query", Severity = IncidentSeverity.Low, Status = IncidentStatus.Resolved,
                Title = "Slow query", Summary = "A chain query took 4 s.", Occurrences = 2,
                FirstSeenUtc = Ist(Today.AddDays(-1), 9, 0), LastSeenUtc = Ist(Today.AddDays(-1), 9, 10), ResolvedUtc = Ist(Today.AddDays(-1), 9, 30),
            });

        db.SystemSettings.Add(new SystemSetting
        {
            Key = SystemSettingKeys.KillSwitchActive, Value = "true", UpdatedBy = "admin", Reason = "Feed down at 198.51.100.7, holding orders",
            UpdatedUtc = Ist(Today, 11, 45),
        });
        db.SaveChanges();
        return (live.Id, stopped.Id);
    }

    /// <summary>The platform's limits as the desk's settings would hold them.</summary>
    private sealed class DeskLimits : IRiskLimitsStore
    {
        public RiskLimitsDto GetLimits() => new()
        {
            MaxDailyLoss = -5000m, MaxOrdersPerMinute = 30, MaxConcurrentRuns = 10, MaxRunsPerUser = 3, Source = "system settings",
            UpdatedBy = "admin", UpdatedUtc = Ist(Today.AddDays(-10), 18, 0),
        };

        public Task UpdateLimitsAsync(RiskLimitsDto newLimits, string updatedBy, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
