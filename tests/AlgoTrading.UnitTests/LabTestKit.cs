using System.Diagnostics;
using AlgoTrading.Api.Configuration;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static AlgoTrading.Api.Services.ProcessProbe;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The Strategy Lab's run machinery in memory: lab_runs rows, the registry and its queue, and a launcher whose
/// "runner" is a process that only waits (no Python).
/// </summary>
internal sealed class LabDesk : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly InMemoryDatabaseRoot _root = new();
    private readonly string _name = $"lab-{Guid.NewGuid():N}";

    public LabDesk()
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDbContext<TradingDbContext>(o => o.UseInMemoryDatabase(_name, _root));
        services.AddSingleton<LabProcessRegistry>();
        services.AddSingleton<ILabRunnerLauncher>(Launcher);
        services.AddSingleton<IProcessProbe>(Probe);
        services.AddScoped<LabRunControl>();
        _services = services.BuildServiceProvider();
    }

    public SleeperLauncher Launcher { get; } = new();

    public ScriptedProbe Probe { get; } = new();

    public LabProcessRegistry Registry => _services.GetRequiredService<LabProcessRegistry>();

    public TradingDbContext Db()
        => new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(_name, _root).Options);

    /// <summary>A control on its own scope, as each request gets one.</summary>
    public async Task<T> WithControl<T>(Func<LabRunControl, Task<T>> action)
    {
        using var scope = _services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<LabRunControl>());
    }

    public Task WithControl(Func<LabRunControl, Task> action)
        => WithControl(async c => { await action(c); return true; });

    public long SeedRun(string status, int? processId = null, string? resultJson = null, string name = "Spark", long? strategyId = null)
    {
        using var db = Db();
        var run = new LabRun
        {
            StrategyId = strategyId,
            Name = name,
            SpecJson = """{"version":1,"name":"Spark","underlying":"NIFTY"}""",
            FromDate = new DateOnly(2025, 12, 4),
            ToDate = new DateOnly(2026, 11, 27),
            Status = status,
            ProcessId = processId,
            ResultJson = resultJson,
            UserId = 1,
            CreatedUtc = DateTime.UtcNow,
            StartedUtc = status == LabRunStatus.Pending ? null : DateTime.UtcNow,
        };
        db.LabRuns.Add(run);
        db.SaveChanges();
        return run.Id;
    }

    public LabRun Run(long id)
    {
        using var db = Db();
        return db.LabRuns.AsNoTracking().Single(x => x.Id == id);
    }

    /// <summary>Waits until the run's status is <paramref name="status"/> (the exit monitor writes it from another thread).</summary>
    public void WaitForStatus(long id, string status)
        => Assert.True(SpinWait.SpinUntil(() => Run(id).Status == status, TimeSpan.FromSeconds(20)),
            $"run {id} stayed {Run(id).Status}, expected {status}");

    public void Dispose()
    {
        foreach (var process in Launcher.Started.Concat(Registry.List().Select(x => x.Process)))
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already gone, or already disposed by the run's close.
            }
        }

        _services.Dispose();
    }
}

/// <summary>Starts a process that only waits, as a run's runner; records which runs it started.</summary>
internal sealed class SleeperLauncher : ILabRunnerLauncher
{
    private readonly List<long> _runIds = new();
    private readonly List<Process> _started = new();

    /// <summary>When set, Start throws this instead: a runner that cannot be launched.</summary>
    public Exception? Fails { get; set; }

    public IReadOnlyList<long> RunIds
    {
        get { lock (_runIds) return _runIds.ToList(); }
    }

    public IReadOnlyList<Process> Started
    {
        get { lock (_runIds) return _started.ToList(); }
    }

    public Process Start(long runId)
    {
        lock (_runIds) _runIds.Add(runId);
        if (Fails is { } failure) throw failure;

        var info = TestSleeper.StartInfo();
        info.UseShellExecute = false;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.Start();
        lock (_runIds) _started.Add(process);
        return process;
    }
}

/// <summary>Answers every probe with <see cref="Answer"/>; Dead unless told otherwise.</summary>
internal sealed class ScriptedProbe : IProcessProbe
{
    public Outcome Answer { get; set; } = Outcome.Dead;

    private readonly List<(int Pid, string Marker, long? RunId)> _calls = new();

    public IReadOnlyList<(int Pid, string Marker, long? RunId)> Calls
    {
        get { lock (_calls) return _calls.ToList(); }
    }

    public ProbeResult Probe(int pid, string marker, long? runId)
    {
        lock (_calls) _calls.Add((pid, marker, runId));
        return new ProbeResult(Answer, null);
    }
}

/// <summary>Stands in for the process runner: records what would be started and answers with a scripted output.</summary>
internal sealed class FakeToolRunner : IToolProcessRunner
{
    public Func<ToolProcessOutput> Answer { get; set; } = () => new ToolProcessOutput(0, "{}", string.Empty, false);

    public ProcessStartInfo? StartInfo { get; private set; }

    public string? Stdin { get; private set; }

    public TimeSpan? Timeout { get; private set; }

    public int Calls { get; private set; }

    public Task<ToolProcessOutput> RunAsync(ProcessStartInfo startInfo, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls++;
        StartInfo = startInfo;
        Stdin = stdin;
        Timeout = timeout;
        return Task.FromResult(Answer());
    }
}

/// <summary>An engine directory holding the two Lab scripts (empty files: nothing here runs Python).</summary>
internal sealed class LabEngine : IDisposable
{
    public LabEngine()
    {
        Directory = Path.Combine(Path.GetTempPath(), $"lab-engine-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(Path.Combine(Directory, "tools"));
        File.WriteAllText(Path.Combine(Directory, "tools", LabProcesses.ToolScript), string.Empty);
        File.WriteAllText(Path.Combine(Directory, "tools", LabProcesses.RunnerScript), string.Empty);

        Locator = new PythonEngineLocator(
            Options.Create(new StrategyRunnerOptions { EngineDirectory = Directory, PythonExecutable = "python-under-test" }),
            RecapClockTests.Inert<IWebHostEnvironment>.Create());
    }

    public string Directory { get; }

    public PythonEngineLocator Locator { get; }

    public FakeToolRunner Runner { get; } = new();

    public LabTool Tool() => new(Locator, Runner, NullLogger<LabTool>.Instance);

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch (IOException) { /* best effort */ }
    }
}
