using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.UnitTests;

/// <summary>The Lab's saved strategies: save, read, change, list and delete.</summary>
public class LabStrategiesTests
{
    private readonly string _database = $"lab-strategies-{Guid.NewGuid():N}";

    private TradingDbContext Db() => new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(_database).Options);

    private static LabStrategies Service(TradingDbContext db) => new(db, new LabRunViews(db));

    private static LabRequests.StrategyInput Input(string name = "Spark", string text = "candle 1 is the 09:20 candle", string? spec = """{"name":"Spark","underlying":"NIFTY"}""")
        => new(name, text, spec);

    [Fact]
    public async Task A_saved_strategy_reads_back_with_its_words_and_spec()
    {
        long id;
        await using (var db = Db())
        {
            id = await Service(db).CreateAsync(Input(), userId: 1, CancellationToken.None);
        }

        await using var read = Db();
        var strategy = await Service(read).GetAsync(id, CancellationToken.None);

        Assert.NotNull(strategy);
        Assert.Equal("Spark", strategy!.Name);
        Assert.Equal("candle 1 is the 09:20 candle", strategy.Text);
        Assert.Equal("NIFTY", strategy.Spec!.Value.GetProperty("underlying").GetString());
        Assert.Equal(strategy.CreatedUtc, strategy.UpdatedUtc);
        Assert.Equal(1, read.LabStrategies.Single().UserId);
    }

    [Fact]
    public async Task Words_alone_save_with_a_null_spec()
    {
        await using var db = Db();
        var service = Service(db);
        var id = await service.CreateAsync(Input(spec: null), 1, CancellationToken.None);

        Assert.Null((await service.GetAsync(id, CancellationToken.None))!.Spec);
    }

    [Fact]
    public async Task An_update_replaces_name_words_and_spec_and_moves_updated()
    {
        long id;
        DateTime created;
        await using (var db = Db())
        {
            var service = Service(db);
            id = await service.CreateAsync(Input(), 1, CancellationToken.None);
            created = (await service.GetAsync(id, CancellationToken.None))!.CreatedUtc;
        }

        await Task.Delay(5);
        await using (var db = Db())
        {
            var updated = await Service(db).UpdateAsync(id, Input("Spark v2", "stop at candle 2's other end", null), CancellationToken.None);
            Assert.NotNull(updated);
        }

        await using var read = Db();
        var strategy = await Service(read).GetAsync(id, CancellationToken.None);
        Assert.Equal("Spark v2", strategy!.Name);
        Assert.Equal("stop at candle 2's other end", strategy.Text);
        Assert.Null(strategy.Spec);
        Assert.Equal(created, strategy.CreatedUtc);
        Assert.True(strategy.UpdatedUtc > created);
    }

    [Fact]
    public async Task A_missing_strategy_is_null_or_false_never_created()
    {
        await using var db = Db();
        var service = Service(db);

        Assert.Null(await service.GetAsync(5, CancellationToken.None));
        Assert.Null(await service.UpdateAsync(5, Input(), CancellationToken.None));
        Assert.False(await service.DeleteAsync(5, CancellationToken.None));
        Assert.False(await service.ExistsAsync(5, CancellationToken.None));
        Assert.Empty(db.LabStrategies);
    }

    [Fact]
    public async Task The_list_puts_the_latest_change_first_with_each_strategys_newest_run()
    {
        long older, newer;
        await using (var db = Db())
        {
            var service = Service(db);
            older = await service.CreateAsync(Input("Older"), 1, CancellationToken.None);
            await Task.Delay(5);
            newer = await service.CreateAsync(Input("Newer"), 1, CancellationToken.None);

            db.LabRuns.Add(new LabRun
            {
                StrategyId = older, Name = "Older", SpecJson = "{}", Status = LabRunStatus.Completed,
                ResultJson = """{"summary":{"net":2600,"trades":1}}""", UserId = 1, CreatedUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await using var read = Db();
        var list = await Service(read).ListAsync(CancellationToken.None);

        Assert.Equal(new[] { newer, older }, list.Select(x => x.Id));
        Assert.Null(list[0].LastRun);
        Assert.Equal(LabRunStatus.Completed, list[1].LastRun!.Status);
        Assert.Equal(2600m, list[1].LastRun!.Net);
        Assert.Equal(1, list[1].LastRun!.Trades);
    }

    [Fact]
    public async Task Delete_removes_the_strategy()
    {
        await using var db = Db();
        var service = Service(db);
        var id = await service.CreateAsync(Input(), 1, CancellationToken.None);

        Assert.True(await service.DeleteAsync(id, CancellationToken.None));
        Assert.Null(await service.GetAsync(id, CancellationToken.None));
    }

    [Fact]
    public void A_run_outlives_its_strategy_the_database_sets_its_link_to_null()
    {
        using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql("Host=unused").Options);
        var foreignKey = Assert.Single(db.Model.FindEntityType(typeof(LabRun))!.GetForeignKeys());

        Assert.Equal(typeof(LabStrategy), foreignKey.PrincipalEntityType.ClrType);
        Assert.Equal(nameof(LabRun.StrategyId), Assert.Single(foreignKey.Properties).Name);
        Assert.Equal(DeleteBehavior.SetNull, foreignKey.DeleteBehavior);
        Assert.Equal("lab_runs", db.Model.FindEntityType(typeof(LabRun))!.GetTableName());
        Assert.Equal("jsonb", db.Model.FindEntityType(typeof(LabRun))!.FindProperty(nameof(LabRun.ResultJson))!.GetColumnType());
        Assert.Equal("lab_strategies", db.Model.FindEntityType(typeof(LabStrategy))!.GetTableName());
    }
}
