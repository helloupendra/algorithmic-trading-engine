using System.Text.Json.Nodes;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AlgoTrading.UnitTests.AiTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// Claude through the owner's Claude Code CLI (owner, 7 Dec 2026): the chains while it is on, what the CLI is started
/// with (no tools, nothing of the desk's environment), how its JSON answer and its failures are read, and the tool loop
/// through the gateway. No CLI is started: <see cref="FakeRunner"/> answers as the CLI's <c>--output-format json</c> does.
/// </summary>
public sealed class AiClaudeCodeTests : IDisposable
{
    private const string Opus = "claude-code:claude-opus-5-6";
    private const string Opus55 = "claude-code:claude-opus-5-5";
    private const string Sonnet = "claude-code:claude-sonnet-5-5";
    private const string Haiku = "claude-code:claude-haiku-5-5";
    private const string Token = "sk-ant-oat01-made-up-token-for-tests-only";

    private readonly string _home = Directory.CreateTempSubdirectory("openfno-cc-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private static AiSettings On(Action<AiSettings>? tweak = null) => Settings(s =>
    {
        s.ClaudeCode.Enabled = true;
        tweak?.Invoke(s);
    });

    private ClaudeCodeChatClient Client(AiTestKit.Monitor monitor, FakeRunner runner, string? token = Token)
    {
        string file = Path.Combine(_home, ClaudeCodeChatClient.TokenFile);
        if (token is null)
        {
            File.Delete(file);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, token + "\n");
        }

        return new ClaudeCodeChatClient(monitor, new ConfigurationBuilder().Build(), runner, _home);
    }

    private static AiGateway Gateway(Services ai, ClaudeCodeChatClient cli) =>
        new(ai.Db, new AiSettingsStore(ai.Db, null, ai.Options), ai.Client, ai.Limiter, ai.Toolbox, ai.Health, ai.Options,
            NullLogger<AiGateway>.Instance, router: new AiChatRouter(ai.Client, ai.ClaudeClient, ai.OpenClient, cli));

    private static AiChatRequest Request(IReadOnlyList<AiToolSpec>? tools = null, bool closed = false) =>
        new([new AiMessage("user", "How did my runs do today?")], "You are the desk assistant.", 1024, 0.2, tools, closed);

    private static async Task<(AiAttemptEnd End, string Text)> Stream(ClaudeCodeChatClient client, string model, AiChatRequest request)
    {
        var text = new System.Text.StringBuilder();
        var end = await client.StreamAsync(model, request, p =>
        {
            if (p is AiStreamPiece.Content c) text.Append(c.Text);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);
        return (end, text.ToString());
    }

    // ---------- chains and routing ----------

    [Fact]
    public void While_it_is_on_every_chat_tier_is_claude_code_first_and_the_model_follows_the_tier_s_volume()
    {
        var judge = AiCatalog.Tier("judge")!;
        Assert.Equal([Opus, Opus55, Sonnet], judge.DefaultFor(bedrock: false, bedrockOpen: true, claudeCode: true));
        Assert.Equal([Sonnet, Haiku], AiCatalog.Tier("analyst")!.DefaultFor(false, true, true));
        Assert.Equal([Haiku, Sonnet], AiCatalog.Tier("extract")!.DefaultFor(false, true, true));
        // Before Claude on Bedrock too; and off, the chains are as they were.
        Assert.Equal([Opus, Opus55, Sonnet], judge.DefaultFor(bedrock: true, bedrockOpen: true, claudeCode: true));
        Assert.All(judge.DefaultFor(false, true, false), m => Assert.False(AiCatalog.IsClaudeCode(m)));
    }

    [Fact]
    public async Task The_settings_store_gives_untouched_tiers_and_agents_the_claude_code_chain()
    {
        var ai = Build(On(s => s.BedrockOpen.Enabled = true));
        var state = await new AiSettingsStore(ai.Db, null, ai.Options).LoadAsync();
        Assert.Equal([Opus, Opus55, Sonnet], state.Tier("judge").Chain);
        Assert.Equal([Opus, Opus55, Sonnet], state.Agent(AiCatalog.DeskAssistant).Chain);
        // The hard calls and the bug finder are Opus; the reports and the many small calls keep the smaller models.
        Assert.All(new[] { AiCatalog.IncidentExplainer, AiCatalog.AiTrader, AiCatalog.Validator, AiCatalog.RiskMemo, AiCatalog.TradeReviewer, AiCatalog.StrategyResearcher },
            a => Assert.Equal(Opus, state.Agent(a).Chain[0]));
        Assert.All(new[] { AiCatalog.MarketImpact, AiCatalog.TechnicalAnalyst, AiCatalog.OptionsAnalyst, AiCatalog.MacroAnalyst },
            a => Assert.Equal(Sonnet, state.Agent(a).Chain[0]));
        Assert.All(new[] { AiCatalog.NewsAnalyst, AiCatalog.DataCurator, AiCatalog.ComplianceTriage, AiCatalog.ExecutionReporter },
            a => Assert.Equal(Haiku, state.Agent(a).Chain[0]));
    }

    [Fact]
    public void A_claude_code_id_goes_to_the_cli_and_never_to_nvidia_and_a_chain_may_name_it()
    {
        var ai = Build(On());
        var cli = Client(ai.Options, new FakeRunner());
        var router = new AiChatRouter(ai.Client, ai.ClaudeClient, ai.OpenClient, cli);

        Assert.Same(cli, router.For(Sonnet));
        Assert.False(ai.Client.Serves(Sonnet));
        Assert.Same(ai.Client, router.For(Judge1));
        Assert.Null(AiSettingsStore.ChainProblem([Sonnet, Haiku], AiCatalog.ClaudeCodeModelIds));
        Assert.Equal(AiCatalog.ClaudeCodeProviderName, AiCatalog.ProviderOf(Haiku));
    }

    [Fact]
    public void It_cannot_be_asked_while_off_or_without_a_token()
    {
        var off = Build();
        Assert.Contains("off", Client(off.Options, new FakeRunner()).Unavailable(off.Options.CurrentValue));

        var noToken = Build(On());
        Assert.Contains("no Claude Code token", Client(noToken.Options, new FakeRunner(), token: null).Unavailable(noToken.Options.CurrentValue));

        var ready = Build(On());
        Assert.Null(Client(ready.Options, new FakeRunner()).Unavailable(ready.Options.CurrentValue));
        Assert.True(ready.Options.CurrentValue.ProviderConfigured);
    }

    // ---------- what the CLI is started with ----------

    [Fact]
    public async Task The_cli_runs_with_no_tools_no_settings_no_session_and_the_cli_s_own_model_id()
    {
        var ai = Build(On());
        var runner = new FakeRunner(Ok("Fine."));
        await Stream(Client(ai.Options, runner), Sonnet, Request());

        var run = Assert.Single(runner.Runs);
        var args = run.Arguments.ToList();
        Assert.Equal("-p", args[0]);
        Assert.Equal("claude-sonnet-5-5", After(args, "--model"));
        Assert.Equal(string.Empty, After(args, "--tools"));
        Assert.Equal(string.Empty, After(args, "--setting-sources"));
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--disable-slash-commands", args);
        Assert.Contains("--no-session-persistence", args);
        Assert.Equal("json", After(args, "--output-format"));
        Assert.DoesNotContain("--dangerously-skip-permissions", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--allowed", StringComparison.OrdinalIgnoreCase) || a == "--add-dir");

        // The system prompt goes in a file of the run's own folder, the agent's prompt first.
        string system = run.Files[After(args, "--system-prompt-file")];
        Assert.StartsWith("You are the desk assistant.", system);
        Assert.Contains("# How you answer", system);
        Assert.Contains("How did my runs do today?", run.Stdin);
    }

    [Fact]
    public async Task The_cli_gets_its_own_home_the_token_and_nothing_else_of_the_desk_s_environment()
    {
        Environment.SetEnvironmentVariable("OPENFNO_TEST_DB_PASSWORD", "do-not-pass");
        try
        {
            var ai = Build(On());
            var runner = new FakeRunner(Ok("Fine."));
            await Stream(Client(ai.Options, runner), Haiku, Request());

            var env = Assert.Single(runner.Runs).Environment;
            Assert.Equal(Token, env[ClaudeCodeChatClient.TokenVariable]);
            Assert.Equal(Path.Combine(_home, ".local", "share", "openfno", "claude-code"), env["HOME"]);
            Assert.True(Directory.Exists(env["HOME"]));
            Assert.Equal("1", env["DISABLE_AUTOUPDATER"]);
            Assert.Equal("1", env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]);
            Assert.DoesNotContain("OPENFNO_TEST_DB_PASSWORD", env.Keys);
            var allowed = new HashSet<string>
            {
                "PATH", "LANG", "LC_ALL", "TZ", "HTTPS_PROXY", "NO_PROXY", "HOME", ClaudeCodeChatClient.TokenVariable,
                "DISABLE_AUTOUPDATER", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING",
            };
            Assert.All(env.Keys, k => Assert.Contains(k, allowed));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENFNO_TEST_DB_PASSWORD", null);
        }
    }

    // ---------- reading the answer ----------

    [Fact]
    public async Task An_answer_is_its_text_in_one_piece_with_the_tokens_it_used()
    {
        var ai = Build(On());
        var (end, text) = await Stream(Client(ai.Options, new FakeRunner(Ok("Run 412 lost ₹3,672.50.", input: 3, cacheRead: 900, cacheWrite: 100, output: 40))), Opus, Request());

        Assert.Equal("Run 412 lost ₹3,672.50.", text);
        Assert.Equal("stop", end.FinishReason);
        Assert.Empty(end.ToolCalls);
        Assert.Equal(new AiUsage(1003, 40, 1043) { CacheReadTokens = 900, CacheWriteTokens = 100 }, end.Usage);
    }

    [Fact]
    public async Task Tools_asked_for_come_back_as_tool_calls_with_their_arguments()
    {
        var ai = Build(On());
        var tools = new List<AiToolSpec> { new(AiToolNames.Runs, "Runs and net P&L for a day.", new JsonObject { ["type"] = "object" }) };
        var runner = new FakeRunner(Ok("", calls: new JsonArray(new JsonObject { ["name"] = AiToolNames.Runs, ["arguments"] = new JsonObject { ["date"] = "2026-12-07" } })));
        var (end, text) = await Stream(Client(ai.Options, runner), Opus, Request(tools));

        Assert.Equal(string.Empty, text);
        Assert.Equal("tool_calls", end.FinishReason);
        var call = Assert.Single(end.ToolCalls);
        Assert.Equal(AiToolNames.Runs, call.Name);
        Assert.Equal("""{"date":"2026-12-07"}""", call.Arguments);
        Assert.Contains("Tools you may call", runner.Runs[0].Stdin);
        Assert.Contains("Runs and net P&L for a day.", runner.Runs[0].Stdin);
    }

    [Fact]
    public void The_transcript_names_each_tool_s_result_and_closed_tools_are_said_so()
    {
        var messages = new List<AiMessage>
        {
            new("user", "How did my runs do?"),
            new("assistant", "", [new AiToolCall("c1", AiToolNames.Runs, """{"date":"2026-12-07"}""")]),
            new("tool", """{"runs":[]}""", null, "c1"),
        };
        var tools = new List<AiToolSpec> { new(AiToolNames.Runs, "Runs.", new JsonObject()) };
        var (_, prompt) = ClaudeCodeChatClient.BuildPrompt(new AiChatRequest(messages, "", 512, 0, tools, ToolsClosed: true));

        Assert.Contains("## Question\nHow did my runs do?", prompt);
        Assert.Contains($"(called {AiToolNames.Runs} [c1] with {{\"date\":\"2026-12-07\"}})", prompt);
        Assert.Contains($"## Result of {AiToolNames.Runs} [c1]\n{{\"runs\":[]}}", prompt);
        Assert.Contains("No more tools may be called now", prompt);
    }

    [Fact]
    public void With_the_tools_closed_a_tool_asked_for_is_dropped()
    {
        var run = Ok("Here is what I have.", calls: new JsonArray(new JsonObject { ["name"] = AiToolNames.Runs, ["arguments"] = new JsonObject() }));
        var (text, calls, _) = ClaudeCodeChatClient.ReadResult(run, Token, toolsClosed: true);
        Assert.Equal("Here is what I have.", text);
        Assert.Empty(calls);
    }

    [Fact]
    public void An_answer_object_written_out_as_text_is_read_as_the_object_and_an_agent_s_own_json_is_left_alone()
    {
        // Haiku on 7 Dec 2026: the whole object inside "text".
        var (text, calls, _) = ClaudeCodeChatClient.ReadResult(Ok("""{"text": "OK", "tool_calls": []}"""), Token);
        Assert.Equal("OK", text);
        Assert.Empty(calls);

        // In the plain result, in a code fence, with a tool asked for.
        string fenced = "```json\n{\"text\": \"\", \"tool_calls\": [{\"name\": \"get_runs\", \"arguments\": {}}]}\n```";
        var plain = new ClaudeCodeRun(0, new JsonObject { ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["result"] = fenced }.ToJsonString(), "", false);
        var (_, asked, _) = ClaudeCodeChatClient.ReadResult(plain, Token);
        Assert.Equal(AiToolNames.Runs, Assert.Single(asked).Name);

        // The News Analyst's own JSON answer is its text, unchanged.
        string own = """{"events":[{"headline":"RBI holds rates","impact":"low"}]}""";
        Assert.Equal(own, ClaudeCodeChatClient.ReadResult(Ok(own), Token).Text);
    }

    // ---------- failures ----------

    [Fact]
    public async Task A_usage_limit_is_capacity_so_the_gateway_asks_once_more_then_moves_on()
    {
        var ai = Build(On());
        var limit = Error("Claude AI usage limit reached|1765100000", status: 429);
        await AssertFails(ai, new FakeRunner(limit), "usage limit", 429);
        Assert.True(AiGateway.IsCapacityRefusal(new AiAttemptFailedException("provider error: Claude usage limit reached (capacity): x", 429)));
    }

    [Fact]
    public async Task A_sign_in_that_no_longer_works_says_so_and_never_repeats_the_token()
    {
        var ai = Build(On());
        var runner = new FakeRunner(new ClaudeCodeRun(1, "", $"Invalid API key · token {Token} was refused · Please run /login", false));
        var ex = await AssertFails(ai, runner, "sign-in did not work", 401);
        Assert.DoesNotContain(Token, ex.Outcome);
        Assert.Contains("[token]", ex.Outcome);
    }

    [Fact]
    public async Task A_run_that_ran_out_of_time_is_a_timeout()
    {
        var ai = Build(On(s => s.ClaudeCode.TimeoutSeconds = 30));
        await AssertFails(ai, new FakeRunner(new ClaudeCodeRun(-1, "", "", TimedOut: true)), "timeout: no answer within 30 s", null);
    }

    [Fact]
    public async Task An_empty_answer_and_output_that_is_not_json_fail_so_the_next_model_is_tried()
    {
        var ai = Build(On());
        await AssertFails(ai, new FakeRunner(Ok("")), "empty answer", null);
        await AssertFails(ai, new FakeRunner(new ClaudeCodeRun(0, "Error: something broke", "", false)), "not JSON", null);
    }

    // ---------- through the gateway ----------

    [Fact]
    public async Task The_desk_assistant_runs_its_tool_loop_on_claude_code_and_falls_back_down_the_chain()
    {
        var runs = new FakeTool(AiToolNames.Runs, _ => new { runs = new[] { new { runId = 412, netPnl = -3672.5 } } });
        var ai = Build(On(s => s.BedrockOpen.Enabled = true), tools: runs);
        var runner = new FakeRunner(
            Error("Claude AI usage limit reached", status: 429),                     // round 1, Opus 5.6 and 5.5: no room
            Error("Claude AI usage limit reached", status: 429),
            Ok("", calls: new JsonArray(new JsonObject { ["name"] = AiToolNames.Runs, ["arguments"] = new JsonObject() })), // Sonnet asks
            Ok("Run 412 lost ₹3,672.50 (get_runs)."));                                // round 2 starts at Opus again, which answers
        var cli = Client(ai.Options, runner);

        var result = await Gateway(ai, cli).AskAsync(Question("How did my runs do today?"), new RecordingSink(), CancellationToken.None);

        Assert.Equal(AiCallOutcome.Ok, result.Outcome);
        Assert.Equal("Run 412 lost ₹3,672.50 (get_runs).", result.Text);
        Assert.Equal(1, runs.Calls);
        Assert.Equal(Opus, result.Model);
        Assert.Equal(["claude-opus-5-6", "claude-opus-5-5", "claude-sonnet-5-5", "claude-opus-5-6"], runner.Runs.Select(r => After(r.Arguments.ToList(), "--model")));
        Assert.Contains("## Result of get_runs", runner.Runs[3].Stdin);
        Assert.Contains("-3672.5", runner.Runs[3].Stdin);
        Assert.Empty(ai.Provider.Requests);
    }

    [Theory]
    [InlineData("claude-opus-5-6", Opus)]
    [InlineData("claude-opus-5-6[1m]", Opus)]
    [InlineData(null, Opus)]
    [InlineData("claude-opus-5-5", Opus55)]
    public async Task The_call_names_the_model_that_answered_not_the_one_asked(string? answered, string named)
    {
        var ai = Build(On());
        var cli = Client(ai.Options, new FakeRunner(Ok("Fine.", answeredBy: answered)));

        var result = await Gateway(ai, cli).AskAsync(Question("How is the desk?"), new RecordingSink(), CancellationToken.None);

        Assert.Equal((AiCallOutcome.Ok, named), (result.Outcome, result.Model));
        Assert.Equal(named, (await ai.Db.AiCalls.SingleAsync()).Model);
    }

    private async Task<AiAttemptFailedException> AssertFails(Services ai, FakeRunner runner, string says, int? status)
    {
        var ex = await Assert.ThrowsAsync<AiAttemptFailedException>(() => Stream(Client(ai.Options, runner), Haiku, Request()));
        Assert.Contains(says, ex.Outcome);
        Assert.Equal(status, ex.HttpStatus);
        return ex;
    }

    private static string After(List<string> args, string flag) => args[args.IndexOf(flag) + 1];

    /// <summary>A successful run, as <c>--output-format json</c> with <c>--json-schema</c> writes it.</summary>
    private static ClaudeCodeRun Ok(string text, JsonArray? calls = null, int input = 2, int cacheRead = 0, int cacheWrite = 800, int output = 30, string? answeredBy = null) =>
        new(0, new JsonObject
        {
            ["modelUsage"] = answeredBy is null ? null : new JsonObject { ["claude-haiku-5-5"] = new JsonObject { ["outputTokens"] = 3 }, [answeredBy] = new JsonObject { ["outputTokens"] = output } },
            ["type"] = "result",
            ["subtype"] = "success",
            ["is_error"] = false,
            ["result"] = "",
            ["structured_output"] = new JsonObject { ["text"] = text, ["tool_calls"] = calls ?? new JsonArray() },
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = input,
                ["cache_read_input_tokens"] = cacheRead,
                ["cache_creation_input_tokens"] = cacheWrite,
                ["output_tokens"] = output,
            },
        }.ToJsonString(), string.Empty, false);

    private static ClaudeCodeRun Error(string message, int? status = null) =>
        new(1, new JsonObject
        {
            ["type"] = "result",
            ["subtype"] = "success",
            ["is_error"] = true,
            ["result"] = message,
            ["api_error_status"] = status,
        }.ToJsonString(), string.Empty, false);

    /// <summary>Answers each run with the next scripted result, and keeps every invocation.</summary>
    private sealed class FakeRunner(params ClaudeCodeRun[] results) : IClaudeCodeRunner
    {
        private readonly Queue<ClaudeCodeRun> _results = new(results);

        public List<ClaudeCodeInvocation> Runs { get; } = [];

        public Task<ClaudeCodeRun> RunAsync(ClaudeCodeInvocation invocation, CancellationToken cancellationToken)
        {
            Runs.Add(invocation);
            return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : new ClaudeCodeRun(1, "", "no script", false));
        }
    }
}
