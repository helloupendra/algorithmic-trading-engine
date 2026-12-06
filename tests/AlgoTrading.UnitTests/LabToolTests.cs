using System.Text.Json;
using AlgoTrading.Api.Services.Lab;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The wrapper around <c>python tools/lab_tool.py &lt;parse|check|chart&gt;</c>: how it is started, what it is
/// given, and what counts as an answer. The process itself is a fake: these are the wrapper's rules.
/// </summary>
public class LabToolTests
{
    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task Check_starts_lab_tool_as_the_backtest_runner_is_started_and_sends_the_spec_on_stdin()
    {
        using var engine = new LabEngine();
        engine.Runner.Answer = () => new ToolProcessOutput(0, """{"ok":true,"spec":{"name":"Spark"},"words":[],"errors":[]}""", string.Empty, false);

        var result = await engine.Tool().CheckAsync(Json("""{"name":"Spark"}"""), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.True(result.Output!.Value.GetProperty("ok").GetBoolean());

        var info = engine.Runner.StartInfo!;
        Assert.Equal("python-under-test", info.FileName);
        Assert.Equal(engine.Directory, info.WorkingDirectory);
        Assert.Equal(new[] { Path.Combine(engine.Directory, "tools", "lab_tool.py"), "check" }, info.ArgumentList);
        Assert.Equal(engine.Directory, info.Environment["PYTHONPATH"]);
        Assert.Equal("1", info.Environment["PYTHONUNBUFFERED"]);
        Assert.Equal("utf-8", info.Environment["PYTHONIOENCODING"]);

        Assert.Equal("""{"spec":{"name":"Spark"}}""", engine.Runner.Stdin);
        Assert.Equal(LabTool.CheckTimeout, engine.Runner.Timeout);
    }

    [Fact]
    public async Task Each_command_has_its_own_budget()
    {
        using var engine = new LabEngine();
        engine.Runner.Answer = () => new ToolProcessOutput(0, "{}", string.Empty, false);
        var tool = engine.Tool();

        await tool.ParseAsync("candle 1 is the 09:20 candle", CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(120), engine.Runner.Timeout);
        Assert.Equal("""{"text":"candle 1 is the 09:20 candle"}""", engine.Runner.Stdin);
        Assert.Equal("parse", engine.Runner.StartInfo!.ArgumentList[1]);

        await tool.CheckAsync(Json("{}"), CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(15), engine.Runner.Timeout);

        await tool.ChartAsync(Json("{}"), Json("""{"n":3}"""), CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(30), engine.Runner.Timeout);
        Assert.Equal("""{"spec":{},"trade":{"n":3}}""", engine.Runner.Stdin);
    }

    [Fact]
    public async Task A_tool_that_runs_out_of_time_is_a_timeout_not_an_answer()
    {
        using var engine = new LabEngine();
        engine.Runner.Answer = () => new ToolProcessOutput(-1, """{"spec":""", "still thinking", TimedOut: true);

        var result = await engine.Tool().ParseAsync("words", CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(LabToolFailure.TimedOut, result.Failure);
        Assert.Equal("The Lab's parse did not finish within 120 seconds.", result.Error);
    }

    [Fact]
    public async Task A_non_zero_exit_fails_with_the_reason_from_stderr()
    {
        using var engine = new LabEngine();
        engine.Runner.Answer = () => new ToolProcessOutput(2, """{"ok":true}""",
            "Traceback (most recent call last):\n  File \"lab_tool.py\", line 9\nValueError: unknown name 'emaa'\n", false);

        var result = await engine.Tool().CheckAsync(Json("{}"), CancellationToken.None);

        Assert.Equal(LabToolFailure.Exited, result.Failure);
        Assert.Null(result.Output);                                  // stdout of a failed run is never an answer
        Assert.EndsWith("ValueError: unknown name 'emaa'", result.Error);
    }

    [Fact]
    public async Task A_non_zero_exit_that_says_nothing_still_says_it_failed()
    {
        using var engine = new LabEngine();
        engine.Runner.Answer = () => new ToolProcessOutput(137, string.Empty, "  ", false);

        var result = await engine.Tool().CheckAsync(Json("{}"), CancellationToken.None);

        Assert.Equal(LabToolFailure.Exited, result.Failure);
        Assert.Equal("The Lab's check failed (exit code 137) and said nothing.", result.Error);
    }

    [Fact]
    public async Task A_long_stderr_is_cut_to_its_end_where_python_puts_the_reason()
    {
        using var engine = new LabEngine();
        var stderr = new string('x', 5000) + "\nRuntimeError: the model did not answer";
        engine.Runner.Answer = () => new ToolProcessOutput(1, string.Empty, stderr, false);

        var result = await engine.Tool().ParseAsync("words", CancellationToken.None);

        Assert.Equal(LabTool.ErrorTail + 1, result.Error!.Length);
        Assert.StartsWith("…", result.Error);
        Assert.EndsWith("RuntimeError: the model did not answer", result.Error);
    }

    [Theory]
    [InlineData("", "The Lab's check returned nothing.")]
    [InlineData("   \n", "The Lab's check returned nothing.")]
    [InlineData("Loading model…\n{\"ok\":true}", "The Lab's check returned output that is not JSON.")]
    [InlineData("{\"ok\":true", "The Lab's check returned output that is not JSON.")]
    [InlineData("[1,2]", "The Lab's check returned a JSON array instead of an object.")]
    public async Task Exit_code_0_with_bad_json_is_bad_output(string stdout, string expected)
    {
        using var engine = new LabEngine();
        engine.Runner.Answer = () => new ToolProcessOutput(0, stdout, string.Empty, false);

        var result = await engine.Tool().CheckAsync(Json("{}"), CancellationToken.None);

        Assert.Equal(LabToolFailure.BadOutput, result.Failure);
        Assert.Equal(expected, result.Error);
    }

    [Fact]
    public async Task Chart_passes_any_json_through()
    {
        using var engine = new LabEngine();
        engine.Runner.Answer = () => new ToolProcessOutput(0, "[[1,2],[3,4]]\n", string.Empty, false);

        var result = await engine.Tool().ChartAsync(Json("{}"), Json("{}"), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(JsonValueKind.Array, result.Output!.Value.ValueKind);
    }

    [Fact]
    public async Task A_missing_script_is_said_before_anything_is_started()
    {
        using var engine = new LabEngine();
        File.Delete(Path.Combine(engine.Directory, "tools", LabProcesses.ToolScript));

        var result = await engine.Tool().CheckAsync(Json("{}"), CancellationToken.None);

        Assert.Equal(LabToolFailure.Missing, result.Failure);
        Assert.Contains("lab_tool.py", result.Error);
        Assert.Equal(0, engine.Runner.Calls);
    }

    /// <summary>The real runner, on a process that is certain to outlive its budget.</summary>
    [Fact]
    public async Task The_process_runner_kills_a_process_that_outlives_its_budget()
    {
        var runner = new ToolProcessRunner(NullLogger<ToolProcessRunner>.Instance);
        var info = TestSleeper.StartInfo();

        var started = DateTime.UtcNow;
        var output = await runner.RunAsync(info, "{}", TimeSpan.FromMilliseconds(300), CancellationToken.None);

        Assert.True(output.TimedOut);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15), "the runner waited for the sleeper instead of killing it");
    }
}
