// src/AlgoTrading.Api/Services/Lab/LabTool.cs
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>What one run of a short-lived tool process came to.</summary>
/// <param name="TimedOut">The budget ran out and the process was killed; the other fields are what it wrote until then.</param>
public sealed record ToolProcessOutput(int ExitCode, string Stdout, string Stderr, bool TimedOut);

/// <summary>Runs a short-lived process: the input on stdin, its whole stdout and stderr back.</summary>
/// <remarks>The seam the tests replace, so the wrapper's rules are tested without Python.</remarks>
public interface IToolProcessRunner
{
    /// <summary>
    /// Starts <paramref name="startInfo"/>, writes <paramref name="stdin"/> and closes it, and waits at most
    /// <paramref name="timeout"/>. The process never outlives the call: on the timeout or on
    /// <paramref name="cancellationToken"/> it is killed (the latter then throws).
    /// </summary>
    Task<ToolProcessOutput> RunAsync(ProcessStartInfo startInfo, string stdin, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IToolProcessRunner"/>
public sealed class ToolProcessRunner(ILogger<ToolProcessRunner> logger) : IToolProcessRunner
{
    public async Task<ToolProcessOutput> RunAsync(ProcessStartInfo startInfo, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.UseShellExecute = false;
        startInfo.StandardInputEncoding = new UTF8Encoding(false);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException("The process did not start.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout);

        // Both pipes are drained from the start: a full one would block the child.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            try
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), budget.Token);
                process.StandardInput.Close();
            }
            catch (IOException ex)
            {
                // The child left without reading its input (a crash at import): its
                // exit code and stderr say why, so wait for those instead.
                logger.LogDebug(ex, "A tool process closed its stdin before reading it.");
            }

            await process.WaitForExitAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Kill(process);
            return new ToolProcessOutput(-1, await Collect(stdoutTask), await Collect(stderrTask), TimedOut: true);
        }
        catch
        {
            // The caller hung up, or the pipe broke: disposing a Process does not stop it.
            Kill(process);
            throw;
        }

        return new ToolProcessOutput(process.ExitCode, await stdoutTask, await stderrTask, TimedOut: false);
    }

    /// <summary>What a killed process wrote before it died; the pipes close with it.</summary>
    private static async Task<string> Collect(Task<string> read)
    {
        try
        {
            return await read.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It went by itself in between.
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException or AggregateException)
        {
            logger.LogWarning(ex, "Could not stop a lab tool process.");
        }
    }
}

/// <summary>Why a call to <c>lab_tool.py</c> gave no answer.</summary>
public enum LabToolFailure
{
    /// <summary><c>tools/lab_tool.py</c> is not in the engine directory.</summary>
    Missing,

    /// <summary>It did not finish within its budget and was killed.</summary>
    TimedOut,

    /// <summary>It exited non-zero; stderr has the reason.</summary>
    Exited,

    /// <summary>It exited 0 but stdout was not the JSON it promised.</summary>
    BadOutput,
}

/// <summary>The answer of one <c>lab_tool.py</c> call: its JSON, or why there is none.</summary>
public sealed record LabToolResult(JsonElement? Output, LabToolFailure? Failure, string? Error)
{
    public bool Ok => Failure is null;

    public static LabToolResult Success(JsonElement output) => new(output, null, null);

    public static LabToolResult Failed(LabToolFailure failure, string error) => new(null, failure, error);
}

/// <summary>
/// <c>python tools/lab_tool.py &lt;parse|check|chart&gt;</c>: one JSON object in on stdin, one JSON answer out on
/// stdout, exit code 0. Non-zero means it failed, and stderr says why.
/// </summary>
/// <remarks>
/// parse asks the desk's language model and gets two minutes; check and chart only read code and data, and get
/// 15 and 30 seconds. Each call is its own process and never outlives its request.
/// </remarks>
public sealed class LabTool
{
    public static readonly TimeSpan ParseTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ChartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How much of stderr an error message carries: the end, where Python puts the reason.</summary>
    internal const int ErrorTail = 800;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly PythonEngineLocator _engine;
    private readonly IToolProcessRunner _runner;
    private readonly ILogger<LabTool> _logger;

    public LabTool(PythonEngineLocator engine, IToolProcessRunner runner, ILogger<LabTool> logger)
    {
        _engine = engine;
        _runner = runner;
        _logger = logger;
    }

    /// <summary>The owner's words to a spec: <c>{spec|null, words, assumptions, errors}</c>.</summary>
    public Task<LabToolResult> ParseAsync(string text, CancellationToken cancellationToken)
        => RunAsync("parse", new { text }, ParseTimeout, requireObject: true, cancellationToken);

    /// <summary>A spec validated, defaults filled and read back in words: <c>{ok, spec, words, errors}</c>.</summary>
    public Task<LabToolResult> CheckAsync(JsonElement spec, CancellationToken cancellationToken)
        => RunAsync("check", new { spec }, CheckTimeout, requireObject: true, cancellationToken);

    /// <summary>The bars behind one trade of a run, passed through as the tool writes them.</summary>
    public Task<LabToolResult> ChartAsync(JsonElement spec, JsonElement trade, CancellationToken cancellationToken)
        => RunAsync("chart", new { spec, trade }, ChartTimeout, requireObject: false, cancellationToken);

    private async Task<LabToolResult> RunAsync(string command, object input, TimeSpan timeout, bool requireObject, CancellationToken cancellationToken)
    {
        var script = _engine.ScriptPath("tools", LabProcesses.ToolScript);
        if (!File.Exists(script))
            return LabToolResult.Failed(LabToolFailure.Missing, $"The Lab tool was not found at '{script}'.");

        var startInfo = LabProcesses.StartInfo(_engine, LabProcesses.ToolScript, command);
        var output = await _runner.RunAsync(startInfo, JsonSerializer.Serialize(input, Json), timeout, cancellationToken);
        return Read(command, output, timeout, requireObject);
    }

    /// <summary>The rules for one finished process: what counts as an answer, and what each failure says.</summary>
    internal LabToolResult Read(string command, ToolProcessOutput output, TimeSpan timeout, bool requireObject)
    {
        if (output.TimedOut)
        {
            _logger.LogWarning("lab_tool {Command} did not finish in {Seconds}s and was stopped.", command, timeout.TotalSeconds);
            return LabToolResult.Failed(LabToolFailure.TimedOut,
                $"The Lab's {command} did not finish within {timeout.TotalSeconds:0} seconds.");
        }

        if (output.ExitCode != 0)
        {
            var reason = Tail(output.Stderr);
            _logger.LogWarning("lab_tool {Command} exited {ExitCode}: {Reason}", command, output.ExitCode, reason);
            return LabToolResult.Failed(LabToolFailure.Exited, reason.Length > 0
                ? reason
                : $"The Lab's {command} failed (exit code {output.ExitCode}) and said nothing.");
        }

        var stdout = output.Stdout.Trim();
        if (stdout.Length == 0)
            return BadOutput(command, "nothing", output);

        JsonElement answer;
        try
        {
            using var document = JsonDocument.Parse(stdout);
            answer = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return BadOutput(command, "output that is not JSON", output);
        }

        if (requireObject && answer.ValueKind != JsonValueKind.Object)
            return BadOutput(command, $"a JSON {answer.ValueKind.ToString().ToLowerInvariant()} instead of an object", output);

        return LabToolResult.Success(answer);
    }

    private LabToolResult BadOutput(string command, string what, ToolProcessOutput output)
    {
        _logger.LogWarning("lab_tool {Command} exited 0 with {What}: {Stdout} {Stderr}", command, what, Tail(output.Stdout), Tail(output.Stderr));
        return LabToolResult.Failed(LabToolFailure.BadOutput, $"The Lab's {command} returned {what}.");
    }

    internal static string Tail(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length <= ErrorTail ? trimmed : "…" + trimmed[^ErrorTail..];
    }
}
