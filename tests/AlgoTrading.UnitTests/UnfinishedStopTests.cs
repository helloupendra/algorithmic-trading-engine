using AlgoTrading.Api.Configuration;
using AlgoTrading.Api.Services;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Reflection;

namespace AlgoTrading.UnitTests;

/// <summary>
/// A stop or a kill switch that could not close everything: the rest is still
/// closed, nothing says "Stopped" over an open position, and the desk goes on.
/// </summary>
public sealed class UnfinishedStopTests
{
    // ------------------------------------------------------------------ the stop

    /// <summary>Squares a run off in the desk's own database, or fails while told to.</summary>
    public class Paper : DispatchProxy
    {
        public Func<TradingDbContext> Db { get; set; } = null!;
        public bool Fails { get; set; }
        /// <summary>Works again from this call on.</summary>
        public int WorksFrom { get; set; } = int.MaxValue;
        public int Calls { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IPaperTradingService.FlattenRunAsync) => FlattenAsync((long)args![0]!),
            _ => throw new NotSupportedException(method.Name),
        };

        private async Task<int> FlattenAsync(long runId)
        {
            Calls++;
            if (Fails && Calls < WorksFrom) throw new DbUpdateException("the database is not answering");
            await using var db = Db();
            var open = await db.PaperPositions.Where(x => x.SimulationRunId == runId && x.Status == "Open").ToListAsync();
            foreach (var position in open) position.Status = "Closed";
            await db.SaveChangesAsync();
            return open.Count;
        }
    }

    private static Paper FailingPaper(RunnerDesk desk)
    {
        var service = DispatchProxy.Create<IPaperTradingService, Paper>();
        var paper = (Paper)(object)service;
        paper.Db = desk.Db;
        paper.Fails = true;
        desk.Paper = service;
        return paper;
    }

    private static void Hold(RunnerDesk desk, long runId, int positions)
    {
        using var db = desk.Db();
        for (int i = 0; i < positions; i++)
            db.PaperPositions.Add(new PaperPosition { SimulationRunId = runId, Status = "Open", Symbol = $"LEG{i}", GroupId = "G", Quantity = 1, Direction = "LONG" });
        db.SaveChanges();
    }

    private static int StopRows(RunnerDesk desk)
    {
        using var db = desk.Db();
        return db.SimulationSignals.Count(x => x.SignalType == StrategyRunControl.RunStoppedSignalType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_that_leaves_positions_open_says_so_and_ends_only_when_they_are_closed(bool withRunner)
    {
        using var desk = new RunnerDesk();
        var paper = FailingPaper(desk);
        long run;
        if (withRunner)
        {
            Assert.IsType<OkObjectResult>(await desk.Start("NIFTY"));
            run = desk.Registry.List().Single().RunId;
        }
        else
        {
            run = desk.SeedRun(RunnerDesk.AdminId, "NIFTY", "Running");
        }

        Hold(desk, run, 2);
        await using var db = desk.Db();
        var control = desk.RunControl(db);

        var result = withRunner
            ? await control.StopAsync(run, "Stopped by admin", flatten: true, "admin")
            : await control.StopOrphanAsync(run, "Stopped by admin", flatten: true, "admin");

        Assert.Equal((true, false, 2), (result.WasRunning, result.Closed, result.StillOpen));
        Assert.StartsWith("2 positions are STILL OPEN.", result.Warning);
        Assert.Equal(3, paper.Calls);
        Assert.NotEqual("Stopped", desk.Runs().Single().Status);
        Assert.Equal(0, StopRows(desk));
        Assert.Equal($"Run #{run}: stopped, but not closed", Assert.Single(desk.Alerts));
        Assert.Empty(desk.Registry.List());

        // Not before its time; then again, without a second alert for the same thing.
        Assert.Equal(0, await control.RetryUnfinishedStopsAsync());
        Assert.Equal(3, paper.Calls);
        Assert.Equal(0, await control.RetryUnfinishedStopsAsync(all: true));
        Assert.Equal(6, paper.Calls);
        Assert.Single(desk.Alerts);

        paper.Fails = false;
        Assert.Equal(1, await control.RetryUnfinishedStopsAsync(all: true));
        Assert.Equal("Stopped", desk.Runs().Single().Status);
        Assert.Equal(1, StopRows(desk));
        Assert.Equal($"Run #{run}: now closed", desk.Alerts.Last());
        Assert.Empty(desk.Registry.UnfinishedStops);
        Assert.Equal(0, await control.RetryUnfinishedStopsAsync(all: true));
    }

    [Fact]
    public async Task A_square_off_that_works_at_the_second_try_is_an_ordinary_stop()
    {
        using var desk = new RunnerDesk();
        var paper = FailingPaper(desk);
        long run = desk.SeedRun(RunnerDesk.AdminId, "NIFTY", "Running");
        Hold(desk, run, 2);
        await using var db = desk.Db();
        var control = desk.RunControl(db);
        paper.WorksFrom = 2;

        var result = await control.StopOrphanAsync(run, "Stopped by admin", flatten: true, "admin");

        Assert.Equal((true, 2, 2), (result.Closed, result.Flattened, paper.Calls));
        Assert.Empty(desk.Alerts);
        Assert.Null(result.Warning);
        Assert.Equal("Stopped", desk.Runs().Single().Status);
    }

    [Fact]
    public async Task A_stop_that_leaves_positions_on_purpose_is_a_finished_stop()
    {
        using var desk = new RunnerDesk();
        var paper = FailingPaper(desk);
        long run = desk.SeedRun(RunnerDesk.AdminId, "NIFTY", "Running");
        Hold(desk, run, 1);
        await using var db = desk.Db();
        var result = await desk.RunControl(db).StopOrphanAsync(run, "Stopped by admin", flatten: false, "admin");
        Assert.True(result.Closed);
        Assert.Equal(0, paper.Calls);
        Assert.Equal("Stopped", desk.Runs().Single().Status);
        Assert.Empty(desk.Registry.UnfinishedStops);
    }

    [Fact]
    public async Task The_guard_loop_goes_on_with_an_unfinished_stop()
    {
        using var desk = new RunnerDesk();
        var paper = FailingPaper(desk);
        long run = desk.SeedRun(RunnerDesk.AdminId, "NIFTY", "Stopping");
        Hold(desk, run, 1);
        using var services = new ServiceCollection()
            .AddScoped(_ => desk.Db())
            .AddScoped(sp => desk.RunControl(sp.GetRequiredService<TradingDbContext>()))
            .BuildServiceProvider();
        var guard = new StrategyRiskGuardService(desk.Registry, services.GetRequiredService<IServiceScopeFactory>(),
            new OneOption(desk.Options), NullLogger<StrategyRiskGuardService>.Instance);

        paper.Fails = false;
        desk.Registry.LeaveUnfinished(run, "Runner exited", "runner", null);
        await guard.SweepOnceAsync(CancellationToken.None);
        await guard.UnfinishedStopsWork;

        Assert.Equal("Stopped", desk.Runs().Single().Status);
        Assert.Empty(desk.Registry.UnfinishedStops);
        Assert.Empty(desk.Alerts);                               // nobody was told it was open
    }

    private sealed class OneOption(StrategyRunnerOptions value) : IOptionsMonitor<StrategyRunnerOptions>
    {
        public StrategyRunnerOptions CurrentValue => value;
        public StrategyRunnerOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<StrategyRunnerOptions, string?> listener) => null;
    }

    // ------------------------------------------------------------------ the square-off

    /// <summary>Refuses to save an order in one contract, as a bad row or a lost connection would.</summary>
    private sealed class RefusesOrdersIn(string symbol) : SaveChangesInterceptor
    {
        public bool On { get; set; } = true;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (On && eventData.Context!.ChangeTracker.Entries<PaperOrder>().Any(x => x.State == EntityState.Added && x.Entity.Symbol == symbol))
                throw new DbUpdateException("the order could not be saved");
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_leg_that_cannot_be_saved_keeps_no_other_open(bool everyRun)
    {
        const string bad = "NSE:NIFTY2692925000CE", good = "NSE:NIFTY2692925000PE";
        var refuses = new RefusesOrdersIn(bad);
        await using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>()
            .UseInMemoryDatabase($"unfinished-{Guid.NewGuid():N}", new InMemoryDatabaseRoot())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(refuses).Options);
        var runs = Enumerable.Range(0, 2).Select(_ => new SimulationRun
        {
            Mode = PaperTradingService.LivePaperMode, Symbol = "NSE:NIFTY50-INDEX", Status = "Running", StrategyName = "Ghost", ParametersJson = "{}",
        }).ToList();
        db.SimulationRuns.AddRange(runs);
        await db.SaveChangesAsync();
        PaperPosition Leg(SimulationRun run, string symbol, string group) => new()
        {
            SimulationRunId = run.Id, StrategyName = "Ghost", GroupId = group, Symbol = symbol, Direction = "LONG", Quantity = 2,
            AveragePrice = 100m, LastMarkPrice = 110m, Status = "Open",
        };
        // The bad leg is first in its group and in the first run: everything after it must still close.
        db.PaperPositions.AddRange(Leg(runs[0], bad, "G1"), Leg(runs[0], good, "G1"), Leg(runs[0], good, "G2"), Leg(runs[1], good, "G1"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new PaperTradingService(db, RecapClockTests.Inert<IRiskManagementService>.Create(), new PositionGreeksTests.FixedLots(65),
            PositionGreeksTests.Sessions());

        if (everyRun) await Assert.ThrowsAsync<AggregateException>(() => service.FlattenAllPositionsAsync());
        else await Assert.ThrowsAsync<DbUpdateException>(() => service.FlattenRunAsync(runs[0].Id, "Stop"));

        var open = await db.PaperPositions.AsNoTracking().Where(x => x.Status == "Open").ToListAsync();
        Assert.Equal(everyRun ? 1 : 2, open.Count);
        Assert.Equal(bad, Assert.Single(open, x => x.SimulationRunId == runs[0].Id).Symbol);
        Assert.DoesNotContain(await db.PaperOrders.AsNoTracking().ToListAsync(), x => x.Symbol == bad);

        // Nothing of the failure is left to be saved with the next thing, and the next try closes it once.
        refuses.On = false;
        await service.FlattenAllPositionsAsync();
        Assert.Equal(0, await db.PaperPositions.CountAsync(x => x.Status == "Open"));
        Assert.Single(await db.PaperOrders.AsNoTracking().Where(x => x.Symbol == bad).ToListAsync());
        Assert.Equal(4, await db.PaperOrders.CountAsync());
    }
}
