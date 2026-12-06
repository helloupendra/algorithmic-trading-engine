using System.Text.Json;
using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.UnitTests;

/// <summary>
/// What the console reads about lab runs: the list (with a completed run's net and trade count taken from its
/// report's summary, and never the report itself) and one run in full.
/// </summary>
public class LabRunViewsTests
{
    private readonly string _database = $"lab-views-{Guid.NewGuid():N}";

    private TradingDbContext Db() => new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(_database).Options);

    private long Seed(string status, string? resultJson = null, string spec = """{"name":"Spark","underlying":"nifty"}""", long? strategyId = null, string name = "Spark")
    {
        using var db = Db();
        var run = new LabRun
        {
            StrategyId = strategyId,
            Name = name,
            SpecJson = spec,
            FromDate = new DateOnly(2025, 12, 4),
            ToDate = new DateOnly(2026, 11, 27),
            Status = status,
            Progress = status == LabRunStatus.Completed ? 100 : 40,
            ResultJson = resultJson,
            UserId = 1,
            CreatedUtc = DateTime.UtcNow,
        };
        db.LabRuns.Add(run);
        db.SaveChanges();
        return run.Id;
    }

    [Fact]
    public async Task The_list_takes_net_and_trades_from_a_completed_runs_summary()
    {
        long completed = Seed(LabRunStatus.Completed, """
            {"spec":{},"summary":{"trades":4120,"net":-108752.4,"charges":322386},"trades":[{"n":1,"pnl":2600.0}]}
            """);
        long running = Seed(LabRunStatus.Running);

        await using var db = Db();
        var list = await new LabRunViews(db).ListAsync(CancellationToken.None);

        Assert.Equal(new[] { running, completed }, list.Select(x => x.Id));   // newest first
        var done = list.Single(x => x.Id == completed);
        Assert.Equal(-108752.4m, done.Net);
        Assert.Equal(4120, done.Trades);
        Assert.Equal("NIFTY", done.Underlying);
        Assert.Equal(new DateOnly(2025, 12, 4), done.From);
        Assert.Equal(new DateOnly(2026, 11, 27), done.To);
        Assert.Equal(100, done.Progress);

        var going = list.Single(x => x.Id == running);
        Assert.Null(going.Net);
        Assert.Null(going.Trades);
        Assert.Equal(40, going.Progress);
    }

    [Fact]
    public async Task A_list_row_never_carries_the_report()
    {
        Seed(LabRunStatus.Completed, """{"summary":{"net":1,"trades":1},"trades":[{"n":1}]}""");

        await using var db = Db();
        var json = JsonSerializer.Serialize(await new LabRunViews(db).ListAsync(CancellationToken.None));

        Assert.DoesNotContain("summary", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("result", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("spec", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"summary":{"net":"-5","trades":"12"}}""", -5, 12)]           // numbers written as text read the same
    [InlineData("""{"summary":{"net":null,"trades":true}}""", null, null)]
    [InlineData("""{"summary":[]}""", null, null)]
    [InlineData("""{"trades":[]}""", null, null)]
    [InlineData("""[1,2]""", null, null)]
    [InlineData("""not json""", null, null)]
    [InlineData(null, null, null)]
    public void A_summary_reads_only_what_is_there(string? json, int? net, int? trades)
    {
        var summary = LabRunViews.ReadSummary(json);
        Assert.Equal(net, (int?)summary.Net);
        Assert.Equal(trades, summary.Trades);
    }

    [Fact]
    public async Task The_list_is_capped_at_200_runs()
    {
        await using (var db = Db())
        {
            for (int i = 0; i < LabRunViews.ListLimit + 5; i++)
            {
                db.LabRuns.Add(new LabRun { Name = $"run {i}", SpecJson = "{}", Status = LabRunStatus.Failed, UserId = 1, CreatedUtc = DateTime.UtcNow });
            }
            await db.SaveChangesAsync();
        }

        await using var read = Db();
        var list = await new LabRunViews(read).ListAsync(CancellationToken.None);
        Assert.Equal(200, list.Count);
        Assert.Equal("run 204", list[0].Name);
        Assert.Null(list[0].Underlying);                               // a spec without an underlying
    }

    [Fact]
    public async Task One_run_carries_its_spec_and_report_as_json()
    {
        long id = Seed(LabRunStatus.Completed, """{"summary":{"net":10},"trades":[]}""", spec: """{"name":"Spark","timeframe":5}""");

        await using var db = Db();
        var run = await new LabRunViews(db).GetAsync(id, CancellationToken.None);

        Assert.NotNull(run);
        Assert.Equal(5, run!.Spec.GetProperty("timeframe").GetInt32());
        Assert.Equal(10, run.Result!.Value.GetProperty("summary").GetProperty("net").GetInt32());
        Assert.Null(await new LabRunViews(db).GetAsync(id + 100, CancellationToken.None));
    }

    [Fact]
    public async Task A_run_without_a_report_has_a_null_result()
    {
        long id = Seed(LabRunStatus.Running);

        await using var db = Db();
        var run = await new LabRunViews(db).GetAsync(id, CancellationToken.None);

        Assert.Null(run!.Result);
        Assert.Equal(LabRunStatus.Running, run.Status);
    }

    [Fact]
    public async Task Each_strategys_last_run_is_its_newest()
    {
        Seed(LabRunStatus.Completed, """{"summary":{"net":100,"trades":3}}""", strategyId: 7);
        long newest = Seed(LabRunStatus.Completed, """{"summary":{"net":-50,"trades":9}}""", strategyId: 7);
        long other = Seed(LabRunStatus.Failed, strategyId: 8);
        Seed(LabRunStatus.Completed, """{"summary":{"net":1}}""");     // no strategy

        await using var db = Db();
        var last = await new LabRunViews(db).LastRunsAsync(new long[] { 7, 8, 9 }, CancellationToken.None);

        Assert.Equal(new long[] { 7, 8 }, last.Keys.Order());
        Assert.Equal(newest, last[7].Id);
        Assert.Equal(-50m, last[7].Net);
        Assert.Equal(9, last[7].Trades);
        Assert.Equal(other, last[8].Id);
        Assert.Equal(LabRunStatus.Failed, last[8].Status);
        Assert.Null(last[8].Net);
    }
}
