// src/AlgoTrading.Api/Services/Lab/LabRunnerLauncher.cs
using System.Diagnostics;
using System.Globalization;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>Starts the runner process of one lab run.</summary>
/// <remarks>The seam the tests replace with a process that only waits, so the run's life is tested without Python.</remarks>
public interface ILabRunnerLauncher
{
    /// <summary>A started <c>lab_runner.py --run-id N</c> with stdout and stderr redirected; throws when it cannot start.</summary>
    Process Start(long runId);
}

/// <inheritdoc cref="ILabRunnerLauncher"/>
public sealed class LabRunnerLauncher(PythonEngineLocator engine) : ILabRunnerLauncher
{
    public Process Start(long runId)
    {
        var script = engine.ScriptPath("tools", LabProcesses.RunnerScript);
        if (!File.Exists(script))
            throw new FileNotFoundException($"The Lab runner was not found at '{script}'. Set StrategyRunner:EngineDirectory.", script);

        var info = LabProcesses.StartInfo(engine, LabProcesses.RunnerScript, "--run-id", runId.ToString(CultureInfo.InvariantCulture));
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("The python process did not start.");
        }

        return process;
    }
}
