// src/AlgoTrading.Api/Services/Lab/LabProcesses.cs
using System.Diagnostics;
using System.Text;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>
/// How the Strategy Lab starts its two Python scripts, <c>tools/lab_runner.py</c> and <c>tools/lab_tool.py</c>:
/// exactly as the backtest runner is started (BacktestController.LaunchRunner).
/// </summary>
/// <remarks>
/// The same interpreter (<see cref="PythonEngineLocator.PythonExecutable"/>), the engine directory as both the
/// working directory and PYTHONPATH (the engine imports its packages absolutely and finds its .env from its own
/// location), unbuffered output so lines arrive as they are printed, and UTF-8 on the pipes: a redirected pipe
/// takes the locale's encoding on Windows, and the engine prints ₹ and →.
/// </remarks>
public static class LabProcesses
{
    public const string RunnerScript = "lab_runner.py";
    public const string ToolScript = "lab_tool.py";

    /// <summary>What a lab runner's command line contains, for the startup check of a stored pid.</summary>
    public const string RunnerMarker = "lab_runner";

    /// <summary>A start for <c>tools/&lt;script&gt; args…</c> with stdout and stderr redirected.</summary>
    public static ProcessStartInfo StartInfo(PythonEngineLocator engine, string script, params string[] arguments)
    {
        var engineDirectory = engine.EngineDirectory;
        var info = new ProcessStartInfo
        {
            FileName = engine.PythonExecutable,
            WorkingDirectory = engineDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // ArgumentList quotes each value, so paths with spaces work on every platform.
        info.ArgumentList.Add(engine.ScriptPath("tools", script));
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        info.Environment["PYTHONPATH"] = engineDirectory;
        info.Environment["PYTHONUNBUFFERED"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        return info;
    }
}
