using System.Data.Common;
using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace AlgoTrading.IntegrationTests;

/// <summary>
/// The Strategy Lab's SQL on a real TimescaleDB with the full migration history. The unit tests run these
/// services on the in-memory provider, which takes another path in two places: the run list reads net and
/// trades from the jsonb report inside the database, and coverage counts IST sessions in SQL. Both run here.
/// The list's queries never fetch a whole report, and a deleted strategy leaves its runs with no link.
/// </summary>
public sealed class LabPostgresTests
{
    private static readonly DateOnly Monday = new(2026, 11, 30);

    [TimescaleFact]
    public async Task The_lab_reads_summaries_and_sessions_in_sql_and_a_run_outlives_its_strategy()
    {
        var admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENFNO_TEST_TIMESCALE")) { Database = "postgres", Pooling = false };
        var name = $"lab_test_{Guid.NewGuid():N}";
        await ExecuteAsync(admin.ConnectionString, $"CREATE DATABASE \"{name}\"");
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = name }.ConnectionString;
            var commands = new CommandLog();
            await using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection).AddInterceptors(commands).Options);
            await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS timescaledb");
            await db.Database.MigrateAsync();

            var (spark, other) = await SeedRunsAsync(db);
            await TheListReadsNetAndTradesWithoutTheReportsAsync(db, commands);
            await EachStrategyShowsItsNewestRunAsync(db, spark, other);
            await CoverageCountsIstSessionsAsync(db);
            await ARunOutlivesItsStrategyAsync(db, spark);
        }
        finally
        {
            await ExecuteAsync(admin.ConnectionString, $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    private static async Task<(long Spark, long Other)> SeedRunsAsync(TradingDbContext db)
    {
        var strategies = new LabStrategies(db, new LabRunViews(db));
        var spark = await strategies.CreateAsync(new LabRequests.StrategyInput("Spark", "09:20 range break", """{"name":"Spark"}"""), 1, CancellationToken.None);
        var other = await strategies.CreateAsync(new LabRequests.StrategyInput("Other", "words only", null), 1, CancellationToken.None);

        // One at a time, so the ids rise in this order: the newest run is the last one saved.
        var at = DateTime.UtcNow;
        foreach (var run in new[]
                 {
                     Run(spark, "Spark 2025", LabRunStatus.Completed, """{"summary":{"net":2600.5,"trades":3},"trades":[{"n":1}]}""", at.AddMinutes(-3)),
                     Run(spark, "Spark 2024", LabRunStatus.Completed, """{"summary":{"net":"-1200","trades":null}}""", at.AddMinutes(-2)),
                     Run(other, "Other", LabRunStatus.Failed, null, at.AddMinutes(-1)),
                     Run(null, "Loose", LabRunStatus.Completed, """{"trades":[]}""", at),
                 })
        {
            db.LabRuns.Add(run);
            await db.SaveChangesAsync();
        }

        db.ChangeTracker.Clear();
        return (spark, other);
    }

    private static async Task TheListReadsNetAndTradesWithoutTheReportsAsync(TradingDbContext db, CommandLog commands)
    {
        commands.Clear();
        var list = await new LabRunViews(db).ListAsync(CancellationToken.None);

        Assert.Equal(["Loose", "Other", "Spark 2024", "Spark 2025"], list.Select(r => r.Name));
        Assert.Equal("NIFTY", list[0].Underlying);
        Assert.Equal((null, null), (list[0].Net, list[0].Trades));
        Assert.Equal((null, null), (list[1].Net, list[1].Trades));
        Assert.Equal((-1200m, null), (list[2].Net, list[2].Trades));
        Assert.Equal((2600.5m, 3), (list[3].Net, list[3].Trades));

        // Every query that names the report asks for summary members only, never the report itself.
        var reads = commands.Where(sql => sql.Contains("\"ResultJson\"", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(reads);
        Assert.All(reads, sql => Assert.DoesNotMatch("\"ResultJson\"(?!\\s*->)", sql));
    }

    private static async Task EachStrategyShowsItsNewestRunAsync(TradingDbContext db, long spark, long other)
    {
        var list = await new LabStrategies(db, new LabRunViews(db)).ListAsync(CancellationToken.None);

        var sparkRow = list.Single(s => s.Id == spark);
        Assert.Equal((LabRunStatus.Completed, -1200m), (sparkRow.LastRun!.Status, sparkRow.LastRun.Net));
        Assert.Equal(LabRunStatus.Failed, list.Single(s => s.Id == other).LastRun!.Status);
    }

    private static async Task CoverageCountsIstSessionsAsync(TradingDbContext db)
    {
        var spot = LabCoverage.Indices["NIFTY"];
        db.Candles.AddRange(
            Candle(spot, "1", Ist(Monday, 9, 15)),
            Candle(spot, "1", Ist(Monday.AddDays(1), 9, 15)),
            Candle(spot, "1", Ist(Monday.AddDays(1), 15, 29)),
            // 00:10 IST on Wednesday is still Tuesday in UTC: the session it counts for is Wednesday.
            Candle(spot, "1", Ist(Monday.AddDays(2), 0, 10)),
            Candle(spot, "1", Ist(Monday.AddDays(3), 9, 15)),
            Candle(spot, "5", Ist(Monday.AddDays(-7), 9, 15)),
            Candle(LabCoverage.Indices["BANKNIFTY"], "1", Ist(Monday.AddDays(-14), 9, 15)));
        db.OptionHistoryBars.AddRange(
            OptionBar("NIFTY", "1m", Ist(Monday.AddDays(1), 9, 15)),
            OptionBar("NIFTY", "1m", Ist(Monday.AddDays(2), 15, 29)),
            OptionBar("NIFTY", "5m", Ist(Monday.AddDays(10), 9, 15)),
            OptionBar("BANKNIFTY", "1m", Ist(Monday.AddDays(-14), 9, 15)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var coverage = await new LabCoverage(db, cache).GetAsync("nifty", CancellationToken.None);

        Assert.Equal((Monday, Monday.AddDays(3)), (coverage.IndexFrom!.Value, coverage.IndexTo!.Value));
        Assert.Equal((Monday.AddDays(1), Monday.AddDays(2)), (coverage.OptionsFrom!.Value, coverage.OptionsTo!.Value));
        // Tuesday and Wednesday, in IST; counted by UTC day it would be Tuesday alone.
        Assert.Equal(2, coverage.Sessions);
    }

    private static async Task ARunOutlivesItsStrategyAsync(TradingDbContext db, long spark)
    {
        Assert.True(await new LabStrategies(db, new LabRunViews(db)).DeleteAsync(spark, CancellationToken.None));
        db.ChangeTracker.Clear();

        var runs = await db.LabRuns.AsNoTracking().Where(r => r.Name.StartsWith("Spark")).ToListAsync();
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Null(r.StrategyId));
    }

    // ---------------------------------------------------------------- plumbing

    private static LabRun Run(long? strategyId, string name, string status, string? resultJson, DateTime createdUtc) => new()
    {
        StrategyId = strategyId, Name = name, SpecJson = """{"name":"x","underlying":"nifty"}""",
        FromDate = new DateOnly(2025, 1, 1), ToDate = new DateOnly(2025, 12, 31), Status = status,
        Progress = status == LabRunStatus.Completed ? 100 : 0, ResultJson = resultJson, UserId = 1, CreatedUtc = createdUtc,
    };

    private static Candle Candle(string symbol, string resolution, DateTime utc) => new()
    {
        Symbol = symbol, Resolution = resolution, TimeStampUtc = utc, Open = 1, High = 1, Low = 1, Close = 1, Volume = 0, SourceKey = "test",
    };

    private static OptionHistoryBar OptionBar(string underlying, string resolution, DateTime utc) => new()
    {
        Underlying = underlying, ExpiryFlag = "WEEK", ExpiryCode = 1, StrikeOffset = 0, Strike = 26000, OptionType = "CE",
        Resolution = resolution, BarStartUtc = utc, Open = 1, High = 1, Low = 1, Close = 1, SourceKey = "test",
    };

    private static DateTime Ist(DateOnly day, int hour, int minute) =>
        new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Utc).AddMinutes(-330);

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The text of every query EF sends.</summary>
    private sealed class CommandLog : DbCommandInterceptor, IEnumerable<string>
    {
        private readonly List<string> _commands = [];

        public void Clear() => _commands.Clear();

        public IEnumerator<string> GetEnumerator() => _commands.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
