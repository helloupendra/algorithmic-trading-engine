using System.Net;
using System.Text.Json;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static AlgoTrading.UnitTests.DeskWriteAccessTests;

namespace AlgoTrading.UnitTests;

/// <summary>
/// /api/Lab through the API's own policies and the controller's own attributes, in an in-process host: who may
/// call what, and a run from the console to its report through the runner's reports. lab_tool.py is a fake;
/// the "runner" is a process that only waits.
/// </summary>
public class LabControllerTests
{
    private const string CheckedSpec = """{"version":1,"name":"Spark three-candle","underlying":"NIFTY","timeframe":5}""";
    private const string RunBody = """{"name":null,"spec":{"name":"Spark three-candle","underlying":"NIFTY"},"from":"2025-12-04","to":"2026-11-27"}""";

    public static TheoryData<string, string, string?> AdminEndpoints => new()
    {
        { "GET", "/api/Lab/strategies", null },
        { "POST", "/api/Lab/strategies", """{"name":"Spark","text":"buy the break"}""" },
        { "GET", "/api/Lab/strategies/1", null },
        { "PUT", "/api/Lab/strategies/1", """{"name":"Spark","text":"buy the break"}""" },
        { "DELETE", "/api/Lab/strategies/1", null },
        { "POST", "/api/Lab/parse", """{"text":"buy the break"}""" },
        { "POST", "/api/Lab/check", """{"spec":{}}""" },
        { "GET", "/api/Lab/coverage?underlying=NIFTY", null },
        { "POST", "/api/Lab/runs", RunBody },
        { "GET", "/api/Lab/runs", null },
        { "DELETE", "/api/Lab/runs/1", null },
        { "POST", "/api/Lab/runs/1/stop", null },
        { "GET", "/api/Lab/runs/1/chart?trade=1", null },
    };

    public static TheoryData<string, string, string?> RunnerEndpoints => new()
    {
        { "GET", "/api/Lab/runs/1", null },
        { "POST", "/api/Lab/runs/1/progress", """{"progress":10,"message":"x"}""" },
        { "POST", "/api/Lab/runs/1/complete", """{"result":{"summary":{}}}""" },
        { "POST", "/api/Lab/runs/1/fail", """{"error":"x"}""" },
    };

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task Only_an_admin_reaches_the_lab(string method, string path, string? body)
    {
        await using var lab = await LabHost.StartAsync(launches: false);

        Assert.Equal(HttpStatusCode.Forbidden, await lab.Host.SendAsync(method, path, body, TraderId));
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Host.SendAsync(method, path, body, ServiceId));   // the runner reads and reports, nothing else
        Assert.Equal(HttpStatusCode.Unauthorized, await lab.Host.SendAsync(method, path, body, userId: null));
        Assert.Equal(0, lab.Engine.Runner.Calls);                                                          // nothing reached Python

        var status = await lab.Host.SendAsync(method, path, body, AdminId);
        Assert.True(status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden), $"{path} answered {(int)status} to the admin");
    }

    [Theory]
    [MemberData(nameof(RunnerEndpoints))]
    public async Task The_runner_and_an_admin_reach_the_runners_endpoints(string method, string path, string? body)
    {
        await using var lab = await LabHost.StartAsync(launches: false);
        lab.SeedRun(LabRunStatus.Running);

        Assert.Equal(HttpStatusCode.Forbidden, await lab.Host.SendAsync(method, path, body, TraderId));
        Assert.Equal(HttpStatusCode.Unauthorized, await lab.Host.SendAsync(method, path, body, userId: null));
        Assert.Equal(LabRunStatus.Running, lab.Run(1).Status);                                             // a trader changed nothing

        foreach (var caller in new[] { ServiceId, AdminId })
        {
            var status = await lab.Host.SendAsync(method, path, body, caller);
            Assert.True(status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden), $"{path} answered {(int)status} to {caller}");
        }
    }

    [Fact]
    public void Every_action_names_its_policy()
    {
        // A new action with no attribute would fall back to "any signed-in user".
        // The runner's own calls; a stored run is also read by a view-only account, as are the lists.
        var runnerActions = new[] { nameof(LabController.ReportProgress), nameof(LabController.CompleteRun), nameof(LabController.FailRun) };
        var readerActions = new[] { nameof(LabController.ListStrategies), nameof(LabController.GetStrategy), nameof(LabController.GetCoverage), nameof(LabController.ListRuns) };

        foreach (var action in typeof(LabController).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
        {
            var authorize = action.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
                .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().ToList();
            var single = Assert.Single(authorize);

            if (action.Name == nameof(LabController.GetRun))
            {
                Assert.Equal(LabController.RunnerOrAdmin + "," + AlgoTrading.Domain.Constants.UserRoles.Viewer, single.Roles);
                Assert.Null(single.Policy);
            }
            else if (runnerActions.Contains(action.Name))
            {
                Assert.Equal(LabController.RunnerOrAdmin, single.Roles);
                Assert.Null(single.Policy);
            }
            else if (readerActions.Contains(action.Name))
            {
                Assert.Equal(LabController.Readers, single.Roles);
                Assert.Null(single.Policy);
            }
            else
            {
                Assert.Equal(AlgoTrading.Api.Security.AuthorizationPolicies.AdminOnly, single.Policy);
                Assert.Null(single.Roles);
            }
        }
    }

    [Fact]
    public async Task A_run_goes_from_the_console_through_the_runners_reports_to_its_report()
    {
        await using var lab = await LabHost.StartAsync(launches: true);
        lab.Engine.Runner.Answer = () => lab.Command switch
        {
            "check" => Ok($$"""{"ok":true,"spec":{{CheckedSpec}},"words":["Buy a call when…"],"errors":[]}"""),
            "chart" => Ok("""{"index":[[1,2]],"option":[[3,4]]}"""),
            _ => Ok("{}"),
        };

        var strategy = await lab.SendJsonAsync("POST", "/api/Lab/strategies", """{"name":"Spark","text":"candle 1 is 09:20"}""", AdminId);
        long strategyId = strategy.GetProperty("id").GetInt64();

        var created = await lab.SendJsonAsync("POST", "/api/Lab/runs",
            $$"""{"strategyId":{{strategyId}},"spec":{"name":"Spark three-candle","underlying":"nifty"},"from":"2025-12-04","to":"2026-11-27"}""", AdminId);
        long runId = created.GetProperty("id").GetInt64();

        // The runner reads its run: the checked spec, defaults filled, and the period.
        var run = await lab.SendJsonAsync("GET", $"/api/Lab/runs/{runId}", null, ServiceId);
        Assert.Equal("Running", run.GetProperty("status").GetString());
        Assert.Equal("Spark three-candle", run.GetProperty("name").GetString());             // the spec's name, none given
        Assert.Equal(5, run.GetProperty("spec").GetProperty("timeframe").GetInt32());
        Assert.Equal("2025-12-04", run.GetProperty("from").GetString());
        Assert.Equal("2026-11-27", run.GetProperty("to").GetString());
        Assert.Equal(strategyId, run.GetProperty("strategyId").GetInt64());

        Assert.Equal(HttpStatusCode.OK, await lab.Host.SendAsync("POST", $"/api/Lab/runs/{runId}/progress", """{"progress":50,"message":"2026-05"}""", ServiceId));
        Assert.Equal(50, lab.Run(runId).Progress);

        const string report = """{"summary":{"trades":7,"net":1234.5},"trades":[{"n":1,"day":"2026-01-05","side":"CE","pnl":2600.0},{"n":2,"day":"2026-01-06","side":"PE","pnl":-1365.5}]}""";
        Assert.Equal(HttpStatusCode.OK, await lab.Host.SendAsync("POST", $"/api/Lab/runs/{runId}/complete", $$"""{"result":{{report}}}""", ServiceId));

        // A late report is refused: the run has its verdict.
        Assert.Equal(HttpStatusCode.Conflict, await lab.Host.SendAsync("POST", $"/api/Lab/runs/{runId}/progress", """{"progress":60}""", ServiceId));

        var list = await lab.SendJsonAsync("GET", "/api/Lab/runs", null, AdminId);
        var row = Assert.Single(list.EnumerateArray());
        Assert.Equal("Completed", row.GetProperty("status").GetString());
        Assert.Equal(1234.5m, row.GetProperty("net").GetDecimal());
        Assert.Equal(7, row.GetProperty("trades").GetInt32());
        Assert.Equal("NIFTY", row.GetProperty("underlying").GetString());
        Assert.False(row.TryGetProperty("result", out _));

        var strategies = await lab.SendJsonAsync("GET", "/api/Lab/strategies", null, AdminId);
        Assert.Equal(runId, strategies[0].GetProperty("lastRun").GetProperty("id").GetInt64());

        var full = await lab.SendJsonAsync("GET", $"/api/Lab/runs/{runId}", null, AdminId);
        Assert.Equal(2, full.GetProperty("result").GetProperty("trades").GetArrayLength());

        // The chart of trade 2: the run's spec and that trade go to lab_tool.py chart; its answer comes back as is.
        var chart = await lab.SendJsonAsync("GET", $"/api/Lab/runs/{runId}/chart?trade=2", null, AdminId);
        Assert.Equal(3, chart.GetProperty("option")[0][0].GetInt32());
        using (var sent = JsonDocument.Parse(lab.Engine.Runner.Stdin!))
        {
            Assert.Equal(-1365.5m, sent.RootElement.GetProperty("trade").GetProperty("pnl").GetDecimal());
            Assert.Equal(5, sent.RootElement.GetProperty("spec").GetProperty("timeframe").GetInt32());
        }
        Assert.Equal(HttpStatusCode.NotFound, await lab.Host.SendAsync("GET", $"/api/Lab/runs/{runId}/chart?trade=9", null, AdminId));

        Assert.Equal(HttpStatusCode.NoContent, await lab.Host.SendAsync("DELETE", $"/api/Lab/runs/{runId}", null, AdminId));
        Assert.Equal(HttpStatusCode.NotFound, await lab.Host.SendAsync("GET", $"/api/Lab/runs/{runId}", null, AdminId));
    }

    [Fact]
    public async Task A_second_run_waits_its_turn_and_deleting_a_running_run_stops_it_first()
    {
        await using var lab = await LabHost.StartAsync(launches: true);
        lab.Engine.Runner.Answer = () => Ok($$"""{"ok":true,"spec":{{CheckedSpec}},"words":[],"errors":[]}""");

        long first = (await lab.SendJsonAsync("POST", "/api/Lab/runs", RunBody, AdminId)).GetProperty("id").GetInt64();
        long second = (await lab.SendJsonAsync("POST", "/api/Lab/runs", RunBody, AdminId)).GetProperty("id").GetInt64();

        Assert.Equal(LabRunStatus.Running, lab.Run(first).Status);
        Assert.Equal(LabRunStatus.Pending, lab.Run(second).Status);

        Assert.Equal(HttpStatusCode.NoContent, await lab.Host.SendAsync("DELETE", $"/api/Lab/runs/{first}", null, AdminId));
        Assert.Equal(LabRunStatus.Running, lab.Run(second).Status);

        Assert.Equal(HttpStatusCode.OK, await lab.Host.SendAsync("POST", $"/api/Lab/runs/{second}/stop", null, AdminId));
        Assert.Equal(LabRunStatus.Stopped, lab.Run(second).Status);
        Assert.Equal(HttpStatusCode.BadRequest, await lab.Host.SendAsync("POST", $"/api/Lab/runs/{second}/stop", null, AdminId));
    }

    [Fact]
    public async Task A_spec_the_check_refuses_is_not_stored()
    {
        await using var lab = await LabHost.StartAsync(launches: true);
        lab.Engine.Runner.Answer = () => Ok("""{"ok":false,"spec":null,"words":[],"errors":["setup.long[0]: unknown name 'emaa'"]}""");

        using var response = await lab.Host.ExchangeAsync("POST", "/api/Lab/runs", RunBody, AdminId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("setup.long[0]: unknown name 'emaa'", body.RootElement.GetProperty("errors")[0].GetString());
        Assert.Equal(0, lab.RunCount());
        Assert.Empty(lab.Launcher.RunIds);
    }

    [Fact]
    public async Task A_run_outside_the_stored_days_is_refused()
    {
        await using var lab = await LabHost.StartAsync(launches: true);
        lab.Engine.Runner.Answer = () => Ok($$"""{"ok":true,"spec":{{CheckedSpec}},"words":[],"errors":[]}""");
        lab.Seed(db =>
        {
            db.Candles.Add(new Candle { Symbol = "NSE:NIFTY50-INDEX", Resolution = "1", TimeStampUtc = new DateTime(2024, 1, 1, 4, 0, 0, DateTimeKind.Utc), SourceKey = "t" });
            db.Candles.Add(new Candle { Symbol = "NSE:NIFTY50-INDEX", Resolution = "1", TimeStampUtc = new DateTime(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc), SourceKey = "t" });
            db.OptionHistoryBars.Add(new OptionHistoryBar { Underlying = "NIFTY", ExpiryFlag = "WEEK", OptionType = "CE", Resolution = "1m", SourceKey = "t", BarStartUtc = new DateTime(2026, 1, 1, 4, 0, 0, DateTimeKind.Utc) });
            db.OptionHistoryBars.Add(new OptionHistoryBar { Underlying = "NIFTY", ExpiryFlag = "WEEK", OptionType = "CE", Resolution = "1m", SourceKey = "t", BarStartUtc = new DateTime(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc) });
        });

        using var response = await lab.Host.ExchangeAsync("POST", "/api/Lab/runs", RunBody, AdminId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("NIFTY data starts on 2026-01-01", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, lab.RunCount());
    }

    [Fact]
    public async Task A_tool_that_times_out_or_fails_answers_504_or_502_with_its_reason()
    {
        await using var lab = await LabHost.StartAsync(launches: false);

        lab.Engine.Runner.Answer = () => new ToolProcessOutput(-1, string.Empty, string.Empty, TimedOut: true);
        Assert.Equal(HttpStatusCode.GatewayTimeout, await lab.Host.SendAsync("POST", "/api/Lab/parse", """{"text":"buy the break"}""", AdminId));

        lab.Engine.Runner.Answer = () => new ToolProcessOutput(1, string.Empty, "RuntimeError: no model is configured", false);
        using var response = await lab.Host.ExchangeAsync("POST", "/api/Lab/parse", """{"text":"buy the break"}""", AdminId);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("RuntimeError: no model is configured", await response.Content.ReadAsStringAsync());

        lab.Engine.Runner.Answer = () => Ok("""{"spec":{"name":"x"},"words":["w"],"assumptions":["a"],"errors":[]}""");
        var parsed = await lab.SendJsonAsync("POST", "/api/Lab/parse", """{"text":"buy the break"}""", AdminId);
        Assert.Equal("a", parsed.GetProperty("assumptions")[0].GetString());
    }

    private static ToolProcessOutput Ok(string stdout) => new(0, stdout, string.Empty, false);

    /// <summary>The Lab controller in the host, over an in-memory database, a fake lab_tool.py and a waiting "runner".</summary>
    private sealed class LabHost : IAsyncDisposable
    {
        private readonly InMemoryDatabaseRoot _root;
        private readonly string _database;

        private LabHost(Host host, LabEngine engine, SleeperLauncher launcher, InMemoryDatabaseRoot root, string database)
        {
            Host = host;
            Engine = engine;
            Launcher = launcher;
            _root = root;
            _database = database;
        }

        public Host Host { get; }
        public LabEngine Engine { get; }
        public SleeperLauncher Launcher { get; }

        /// <summary>The lab_tool.py command of the call being answered.</summary>
        public string Command => Engine.Runner.StartInfo!.ArgumentList[1];

        public static async Task<LabHost> StartAsync(bool launches)
        {
            var engine = new LabEngine();
            var launcher = new SleeperLauncher { Fails = launches ? null : new InvalidOperationException("no runner in this test") };
            var root = new InMemoryDatabaseRoot();
            var database = $"lab-api-{Guid.NewGuid():N}";

            var host = await Host.StartAsync<LabController>(s =>
            {
                s.AddDbContext<TradingDbContext>(o => o.UseInMemoryDatabase(database, root));
                s.AddSingleton(EveryModuleGranted.Create());
                s.AddMemoryCache();
                s.AddSingleton(engine.Locator);
                s.AddSingleton<IToolProcessRunner>(engine.Runner);
                s.AddSingleton<LabTool>();
                s.AddSingleton<LabProcessRegistry>();
                s.AddSingleton<ILabRunnerLauncher>(launcher);
                s.AddSingleton<IProcessProbe>(new ScriptedProbe());
                s.AddScoped<LabRunControl>();
                s.AddScoped<LabCoverage>();
                s.AddScoped<LabRunViews>();
                s.AddScoped<LabStrategies>();
            });
            return new LabHost(host, engine, launcher, root, database);
        }

        private TradingDbContext Db() => new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(_database, _root).Options);

        public void Seed(Action<TradingDbContext> seed)
        {
            using var db = Db();
            seed(db);
            db.SaveChanges();
        }

        public void SeedRun(string status) => Seed(db => db.LabRuns.Add(new LabRun
        {
            Id = 1, Name = "Spark", SpecJson = CheckedSpec, Status = status, UserId = AdminId, CreatedUtc = DateTime.UtcNow,
            FromDate = new DateOnly(2025, 12, 4), ToDate = new DateOnly(2026, 11, 27),
        }));

        public LabRun Run(long id)
        {
            using var db = Db();
            return db.LabRuns.AsNoTracking().Single(x => x.Id == id);
        }

        public int RunCount()
        {
            using var db = Db();
            return db.LabRuns.Count();
        }

        public async Task<JsonElement> SendJsonAsync(string method, string path, string? body, long userId)
        {
            using var response = await Host.ExchangeAsync(method, path, body, userId);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{method} {path} answered {(int)response.StatusCode}: {text}");
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var process in Launcher.Started)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Already gone, or disposed by the run's close.
                }
            }

            await Host.DisposeAsync();
            Engine.Dispose();
        }
    }
}
