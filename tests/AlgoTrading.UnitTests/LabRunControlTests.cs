using System.Diagnostics;
using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Domain.Entities;
using static AlgoTrading.Api.Services.ProcessProbe;

namespace AlgoTrading.UnitTests;

/// <summary>
/// A lab run's life: queued, started one at a time, reported on by its runner, stopped, ended by its runner's
/// exit, and closed after an API restart. The "runner" is a process that only waits.
/// </summary>
public class LabRunControlTests
{
    private const string Report = """{"summary":{"net":-108752,"trades":4120}}""";

    // ------------------------------------------------------------------
    // The queue
    // ------------------------------------------------------------------

    [Fact]
    public async Task A_queued_run_starts_when_nothing_is_running()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Pending);

        await desk.WithControl(c => c.StartNextAsync());

        var row = desk.Run(run);
        Assert.Equal(LabRunStatus.Running, row.Status);
        Assert.NotNull(row.StartedUtc);
        Assert.True(row.ProcessId > 0);
        Assert.Equal(new[] { run }, desk.Launcher.RunIds);
        Assert.True(desk.Registry.Contains(run));
    }

    [Fact]
    public async Task A_second_run_waits_as_pending_until_the_first_has_its_verdict()
    {
        using var desk = new LabDesk();
        long first = desk.SeedRun(LabRunStatus.Pending);
        long second = desk.SeedRun(LabRunStatus.Pending);

        await desk.WithControl(c => c.StartNextAsync());
        await desk.WithControl(c => c.StartNextAsync());               // asked again: still one at a time

        Assert.Equal(LabRunStatus.Running, desk.Run(first).Status);
        Assert.Equal(LabRunStatus.Pending, desk.Run(second).Status);
        Assert.Equal(new[] { first }, desk.Launcher.RunIds);

        await desk.WithControl(c => c.CompleteAsync(first, Report));

        Assert.Equal(LabRunStatus.Completed, desk.Run(first).Status);
        Assert.Equal(LabRunStatus.Running, desk.Run(second).Status);
        Assert.Equal(new[] { first, second }, desk.Launcher.RunIds);
    }

    [Fact]
    public async Task Overlapping_starts_still_start_one_run()
    {
        using var desk = new LabDesk();
        long first = desk.SeedRun(LabRunStatus.Pending);
        long second = desk.SeedRun(LabRunStatus.Pending);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => desk.WithControl(c => c.StartNextAsync())));

        Assert.Equal(new[] { first }, desk.Launcher.RunIds);
        Assert.Equal(LabRunStatus.Pending, desk.Run(second).Status);
    }

    [Fact]
    public async Task A_runner_that_cannot_be_launched_fails_its_run_and_the_next_one_is_tried()
    {
        using var desk = new LabDesk();
        long broken = desk.SeedRun(LabRunStatus.Pending);
        long next = desk.SeedRun(LabRunStatus.Pending);
        desk.Launcher.Fails = new FileNotFoundException("The Lab runner was not found at '/x/tools/lab_runner.py'.");

        await desk.WithControl(c => c.StartNextAsync());

        var row = desk.Run(broken);
        Assert.Equal(LabRunStatus.Failed, row.Status);
        Assert.Contains("lab_runner.py", row.Error);
        Assert.NotNull(row.CompletedUtc);
        Assert.Equal(LabRunStatus.Failed, desk.Run(next).Status);      // tried, and failed the same way
        Assert.Equal(new[] { broken, next }, desk.Launcher.RunIds);
    }

    [Fact]
    public async Task A_running_row_whose_runner_is_gone_does_not_hold_the_queue()
    {
        using var desk = new LabDesk();
        long stale = desk.SeedRun(LabRunStatus.Running, processId: 424242);
        long queued = desk.SeedRun(LabRunStatus.Pending);
        desk.Probe.Answer = Outcome.Dead;

        await desk.WithControl(c => c.StartNextAsync());

        Assert.Equal(LabRunStatus.Failed, desk.Run(stale).Status);
        Assert.Equal(LabRunStatus.Running, desk.Run(queued).Status);
        Assert.Contains(desk.Probe.Calls, call => call == (424242, LabProcesses.RunnerMarker, stale));
    }

    [Fact]
    public async Task A_runner_that_outlived_a_restart_holds_the_queue_until_it_reports()
    {
        using var desk = new LabDesk();
        long survivor = desk.SeedRun(LabRunStatus.Running, processId: 424242);
        long queued = desk.SeedRun(LabRunStatus.Pending);
        desk.Probe.Answer = Outcome.Alive;

        await desk.WithControl(c => c.StartNextAsync());

        Assert.Equal(LabRunStatus.Running, desk.Run(survivor).Status);
        Assert.Equal(LabRunStatus.Pending, desk.Run(queued).Status);
        Assert.Empty(desk.Launcher.RunIds);

        await desk.WithControl(c => c.CompleteAsync(survivor, Report));
        Assert.Equal(LabRunStatus.Running, desk.Run(queued).Status);
    }

    // ------------------------------------------------------------------
    // The runner's reports
    // ------------------------------------------------------------------

    [Fact]
    public async Task Progress_is_recorded_on_a_running_run()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Running);

        var result = await desk.WithControl(c => c.ReportProgressAsync(run, 42, "2026-03 of 2026-11"));

        Assert.Equal(new LabReportResult(LabReportOutcome.Recorded, LabRunStatus.Running), result);
        Assert.Equal(42, desk.Run(run).Progress);
        Assert.Equal("2026-03 of 2026-11", desk.Run(run).Message);

        // A report without a line keeps the last one.
        await desk.WithControl(c => c.ReportProgressAsync(run, 43, null));
        Assert.Equal("2026-03 of 2026-11", desk.Run(run).Message);
    }

    [Theory]
    [InlineData(LabRunStatus.Pending)]
    [InlineData(LabRunStatus.Completed)]
    [InlineData(LabRunStatus.Failed)]
    [InlineData(LabRunStatus.Stopped)]
    public async Task A_run_that_is_not_running_takes_no_report(string status)
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(status, resultJson: status == LabRunStatus.Completed ? Report : null);

        Assert.Equal(new LabReportResult(LabReportOutcome.NotRunning, status), await desk.WithControl(c => c.ReportProgressAsync(run, 50, "late")));
        Assert.Equal(new LabReportResult(LabReportOutcome.NotRunning, status), await desk.WithControl(c => c.CompleteAsync(run, """{"summary":{}}""")));
        Assert.Equal(new LabReportResult(LabReportOutcome.NotRunning, status), await desk.WithControl(c => c.FailAsync(run, "late")));

        var row = desk.Run(run);
        Assert.Equal(status, row.Status);
        Assert.Equal(0, row.Progress);
        Assert.Equal(status == LabRunStatus.Completed ? Report : null, row.ResultJson);
        Assert.Null(row.Error);
    }

    [Fact]
    public async Task A_report_on_no_run_is_not_found()
    {
        using var desk = new LabDesk();

        Assert.Equal(LabReportOutcome.NotFound, (await desk.WithControl(c => c.ReportProgressAsync(99, 1, null))).Outcome);
        Assert.Equal(LabReportOutcome.NotFound, (await desk.WithControl(c => c.CompleteAsync(99, Report))).Outcome);
        Assert.Equal(LabReportOutcome.NotFound, (await desk.WithControl(c => c.FailAsync(99, "x"))).Outcome);
    }

    [Fact]
    public async Task Complete_stores_the_report_and_ends_the_run()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Running);

        var result = await desk.WithControl(c => c.CompleteAsync(run, Report));

        Assert.Equal(new LabReportResult(LabReportOutcome.Recorded, LabRunStatus.Completed), result);
        var row = desk.Run(run);
        Assert.Equal(LabRunStatus.Completed, row.Status);
        Assert.Equal(100, row.Progress);
        Assert.Equal(Report, row.ResultJson);
        Assert.NotNull(row.CompletedUtc);
        Assert.Null(row.Error);
    }

    [Fact]
    public async Task Fail_records_the_runners_reason()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Running);

        await desk.WithControl(c => c.FailAsync(run, "No option bars for NIFTY before 2021-06-01."));

        var row = desk.Run(run);
        Assert.Equal(LabRunStatus.Failed, row.Status);
        Assert.Equal("No option bars for NIFTY before 2021-06-01.", row.Error);
        Assert.Null(row.ResultJson);
        Assert.NotNull(row.CompletedUtc);
    }

    // ------------------------------------------------------------------
    // Stop
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stop_ends_the_runner_and_marks_the_run_stopped()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Pending);
        await desk.WithControl(c => c.StartNextAsync());
        int pid = desk.Launcher.Started.Single().Id;

        var result = await desk.WithControl(c => c.StopAsync(run, "admin"));

        Assert.Equal(new LabStopResult(LabStopOutcome.Stopped, LabRunStatus.Stopped), result);
        var row = desk.Run(run);
        Assert.Equal(LabRunStatus.Stopped, row.Status);
        Assert.Equal("Stopped by admin", row.Message);
        Assert.NotNull(row.CompletedUtc);
        Assert.False(desk.Registry.Contains(run));
        Assert.True(SpinWait.SpinUntil(() => ProcessGone(pid), TimeSpan.FromSeconds(10)), "the runner was left alive");
    }

    [Fact]
    public async Task Stopping_the_running_run_starts_the_queued_one()
    {
        using var desk = new LabDesk();
        long first = desk.SeedRun(LabRunStatus.Pending);
        long second = desk.SeedRun(LabRunStatus.Pending);
        await desk.WithControl(c => c.StartNextAsync());

        await desk.WithControl(c => c.StopAsync(first, "admin"));

        Assert.Equal(LabRunStatus.Stopped, desk.Run(first).Status);
        Assert.Equal(LabRunStatus.Running, desk.Run(second).Status);
    }

    [Fact]
    public async Task A_queued_run_stopped_never_starts()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Pending);

        var result = await desk.WithControl(c => c.StopAsync(run, "admin"));

        Assert.Equal(new LabStopResult(LabStopOutcome.Stopped, LabRunStatus.Stopped), result);
        Assert.Equal("Stopped by admin before it started", desk.Run(run).Message);

        await desk.WithControl(c => c.StartNextAsync());
        Assert.Empty(desk.Launcher.RunIds);
    }

    [Fact]
    public async Task A_stop_waits_for_a_launch_under_way_rather_than_landing_in_its_middle()
    {
        // Between the queue marking a run Running and registering its runner, a Stop
        // that went ahead would leave a runner going for a run that reads Stopped.
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Pending);
        await desk.Registry.StartGate.WaitAsync();                      // a launch is under way

        var stop = desk.WithControl(c => c.StopAsync(run, "admin"));
        await Task.Delay(200);
        Assert.False(stop.IsCompleted);
        Assert.Equal(LabRunStatus.Pending, desk.Run(run).Status);

        desk.Registry.StartGate.Release();
        Assert.Equal(new LabStopResult(LabStopOutcome.Stopped, LabRunStatus.Stopped), await stop);
    }

    [Fact]
    public async Task A_run_that_ended_has_nothing_to_stop_and_keeps_its_verdict()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Completed, resultJson: Report);

        Assert.Equal(new LabStopResult(LabStopOutcome.NotOpen, LabRunStatus.Completed), await desk.WithControl(c => c.StopAsync(run, "admin")));
        Assert.Equal(new LabStopResult(LabStopOutcome.NotFound, null), await desk.WithControl(c => c.StopAsync(999, "admin")));
        Assert.Equal(LabRunStatus.Completed, desk.Run(run).Status);
    }

    [Fact]
    public async Task A_stop_after_the_result_keeps_completed()
    {
        // The runner posted its result and is on its way out when Stop is pressed.
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Pending);
        await desk.WithControl(c => c.StartNextAsync());
        await desk.WithControl(c => c.CompleteAsync(run, Report));
        Assert.True(desk.Registry.Contains(run));                      // its process has not exited yet

        var result = await desk.WithControl(c => c.StopAsync(run, "admin"));

        Assert.Equal(new LabStopResult(LabStopOutcome.Stopped, LabRunStatus.Completed), result);
        Assert.Equal(LabRunStatus.Completed, desk.Run(run).Status);
        Assert.Equal(Report, desk.Run(run).ResultJson);
        Assert.False(desk.Registry.Contains(run));
    }

    [Fact]
    public async Task A_running_row_with_no_runner_behind_it_is_closed_by_stop()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Running, processId: 424242);
        desk.Probe.Answer = Outcome.Dead;

        var result = await desk.WithControl(c => c.StopAsync(run, "admin"));

        Assert.Equal(new LabStopResult(LabStopOutcome.Stopped, LabRunStatus.Stopped), result);
        Assert.Equal(LabRunStatus.Stopped, desk.Run(run).Status);
    }

    [Fact]
    public async Task Delete_refuses_an_open_run_and_removes_an_ended_one()
    {
        using var desk = new LabDesk();
        long open = desk.SeedRun(LabRunStatus.Pending);
        long ended = desk.SeedRun(LabRunStatus.Failed);

        await Assert.ThrowsAsync<InvalidOperationException>(() => desk.WithControl(c => c.DeleteAsync(open)));
        Assert.True(await desk.WithControl(c => c.DeleteAsync(ended)));
        Assert.False(await desk.WithControl(c => c.DeleteAsync(ended)));

        await using var db = desk.Db();
        Assert.Equal(new[] { open }, db.LabRuns.Select(x => x.Id).ToArray());
    }

    // ------------------------------------------------------------------
    // The runner's own exit
    // ------------------------------------------------------------------

    [Fact]
    public async Task A_runner_that_dies_without_a_verdict_fails_its_run_and_the_queue_moves_on()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Pending);
        long next = desk.SeedRun(LabRunStatus.Pending);
        await desk.WithControl(c => c.StartNextAsync());

        desk.Launcher.Started.Single().Kill(entireProcessTree: true);    // killed from outside: a non-zero exit

        desk.WaitForStatus(run, LabRunStatus.Failed);
        Assert.StartsWith("The runner exited with code", desk.Run(run).Error);
        desk.WaitForStatus(next, LabRunStatus.Running);
        Assert.True(SpinWait.SpinUntil(() => !desk.Registry.Contains(run), TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_runner_that_exits_after_its_result_keeps_completed()
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Pending);
        await desk.WithControl(c => c.StartNextAsync());
        await desk.WithControl(c => c.CompleteAsync(run, Report));

        desk.Launcher.Started.Single().Kill(entireProcessTree: true);

        Assert.True(SpinWait.SpinUntil(() => !desk.Registry.Contains(run), TimeSpan.FromSeconds(20)));
        Assert.Equal(LabRunStatus.Completed, desk.Run(run).Status);
        Assert.Null(desk.Run(run).Error);
    }

    [Theory]
    [InlineData(0, "[RUNNER] stopping: SIGTERM", null, LabRunStatus.Stopped, "Runner stopped by SIGTERM before it finished", null)]
    [InlineData(0, "month 4 of 12", null, LabRunStatus.Failed, "The runner exited before reporting a result.", "The runner exited before reporting a result.")]
    [InlineData(1, null, "KeyError: 'underlying'", LabRunStatus.Failed, "Runner exited (code 1)", "KeyError: 'underlying'")]
    [InlineData(137, null, null, LabRunStatus.Failed, "Runner exited (code 137)", "The runner exited with code 137.")]
    public async Task How_a_runner_that_exited_without_a_verdict_ended(int exitCode, string? stdout, string? stderr, string status, string message, string? error)
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Running);
        using var exited = ExitedProcess();
        var entry = new RunningLabRun(run, 1, exited, DateTime.UtcNow) { LastStdoutLine = stdout, LastStderrLine = stderr };

        await desk.WithControl(c => c.HandleExitAsync(entry, exitCode));

        var row = desk.Run(run);
        Assert.Equal(status, row.Status);
        Assert.Equal(message, row.Message);
        Assert.Equal(error, row.Error);
        Assert.NotNull(row.CompletedUtc);
        Assert.True(entry.StopCompletion.Task.IsCompleted);
    }

    // ------------------------------------------------------------------
    // An API restart
    // ------------------------------------------------------------------

    [Fact]
    public async Task At_startup_open_runs_whose_runner_is_gone_are_failed()
    {
        using var desk = new LabDesk();
        long queued = desk.SeedRun(LabRunStatus.Pending);
        long noPid = desk.SeedRun(LabRunStatus.Running);
        long gone = desk.SeedRun(LabRunStatus.Running, processId: 424242);
        long done = desk.SeedRun(LabRunStatus.Completed, resultJson: Report);
        desk.Probe.Answer = Outcome.Dead;

        var result = await desk.WithControl(c => c.ReconcileAtStartupAsync(LabRunControl.RestartReason));

        Assert.Equal(new LabReconcileResult(Failed: 3, LeftOpen: 0), result);
        foreach (var id in new[] { queued, noPid, gone })
        {
            var row = desk.Run(id);
            Assert.Equal(LabRunStatus.Failed, row.Status);
            Assert.Equal("API restarted while the run was going", row.Error);
            Assert.NotNull(row.CompletedUtc);
        }
        Assert.Equal(LabRunStatus.Completed, desk.Run(done).Status);
        Assert.Equal(new[] { (424242, LabProcesses.RunnerMarker, (long?)gone) }, desk.Probe.Calls);
    }

    [Theory]
    [InlineData(Outcome.Alive)]
    [InlineData(Outcome.Unknown)]
    public async Task At_startup_a_runner_still_alive_is_left_to_report(Outcome outcome)
    {
        using var desk = new LabDesk();
        long run = desk.SeedRun(LabRunStatus.Running, processId: 424242);
        desk.Probe.Answer = outcome;

        var result = await desk.WithControl(c => c.ReconcileAtStartupAsync(LabRunControl.RestartReason));

        Assert.Equal(new LabReconcileResult(Failed: 0, LeftOpen: 1), result);
        Assert.Equal(LabRunStatus.Running, desk.Run(run).Status);

        // It can still give its verdict.
        await desk.WithControl(c => c.CompleteAsync(run, Report));
        Assert.Equal(LabRunStatus.Completed, desk.Run(run).Status);
    }

    // ------------------------------------------------------------------

    private static bool ProcessGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;                                                // no such process any more
        }
    }

    /// <summary>A process that has already exited, to hand to the exit path.</summary>
    private static Process ExitedProcess()
    {
        var info = TestSleeper.StartInfo();
        info.UseShellExecute = false;
        info.RedirectStandardOutput = true;
        var process = Process.Start(info)!;
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        return process;
    }
}
