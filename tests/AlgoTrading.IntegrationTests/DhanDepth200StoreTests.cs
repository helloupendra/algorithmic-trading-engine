using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AlgoTrading.IntegrationTests;

/// <summary>
/// The 200-level depth table on a real TimescaleDB: the migration makes it a
/// hypertable of one-day chunks that compress, rows go in and come back as a
/// book, and the read and the size query still work once the day's chunk is
/// compressed.
/// </summary>
public sealed class DhanDepth200StoreTests
{
    private static readonly DateOnly Session = new(2026, 12, 7);
    private static readonly DateTime Open = new(2026, 12, 7, 3, 45, 0, DateTimeKind.Utc);   // 09:15 IST

    [TimescaleFact]
    public async Task Rows_round_trip_through_a_compressed_one_day_chunk()
    {
        var admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENFNO_TEST_TIMESCALE")) { Database = "postgres", Pooling = false };
        var name = $"depth_test_{Guid.NewGuid():N}";
        async Task Execute(string sql)
        {
            await using var connection = new NpgsqlConnection(admin.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        await Execute($"CREATE DATABASE \"{name}\"");
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = name };
            await using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection.ConnectionString).Options);
            await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS timescaledb");
            await db.Database.MigrateAsync();

            Assert.Equal("1 day", await Scalar(db, """
                SELECT time_interval::text AS "Value" FROM timescaledb_information.dimensions
                WHERE hypertable_name = 'dhan_depth200_updates'
                """));

            var store = new DhanDepth200Store(db);
            var batch = new DhanDepth200Batch(Session, "NSE:NIFTY26DECFUT", "NSE_FNO", 58875,
            [
                new(Open, "snapshot", 1, 1, "bid", [2601230, 2601220], [650, 1300], [3, 5], 2601230, 650, 2601220, 2, 1950, 8,
                    Raw: Convert.ToBase64String(new byte[3212]), Note: "first packet of connection 1"),
                new(Open, "snapshot", 1, 1, "ask", [2601240], [325], [2], 2601240, 325, 2601240, 1, 325, 2),
                new(Open.AddMilliseconds(180.5), "change", 2, 1, "bid", [2601240, 2601220], [130, 0], [1, 0], 2601240, 130, 2601230, 2, 780, 4),
                new(Open.AddSeconds(2), "change", 3, 1, "bid", [2601230], [325], [2], 2601240, 130, 2601230, 2, 455, 3),
            ]);

            Assert.Equal(4, await store.StoreAsync(batch));
            Assert.Equal(0, await store.StoreAsync(batch));     // posted again: nothing new

            await AssertTheBookAsync(store);
            Assert.True((await store.ChunkSizesAsync()).Single().TotalBytes > 0);

            // The same reads on the compressed chunk.
            await db.Database.ExecuteSqlRawAsync("SELECT compress_chunk(c) FROM show_chunks('dhan_depth200_updates') c");
            db.ChangeTracker.Clear();
            await AssertTheBookAsync(store);
            var chunk = (await store.ChunkSizesAsync()).Single();
            Assert.True(chunk.Compressed);
            Assert.True(chunk.BeforeCompressionBytes > 0);
            Assert.Equal(DateOnly.FromDateTime(Open), DateOnly.FromDateTime(chunk.DayStartUtc));

            var counts = await store.CountsAsync(Session);
            Assert.Equal(2, counts.Rows["change bid"]);
            Assert.Equal(Open.AddSeconds(2), counts.LastUtc);
        }
        finally
        {
            await Execute($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    private static async Task AssertTheBookAsync(DhanDepth200Store store)
    {
        var range = await store.ReadAsync(58875, Open.AddSeconds(1), Open.AddSeconds(5), maxRows: 100);

        Assert.True(range.Bid!.Verified, range.Bid.Problem);
        Assert.Equal([(2601240, 130, 1), (2601230, 650, 3)], range.Bid.BestFirst());
        Assert.Equal(Open.AddMilliseconds(180.5), range.Bid.ThroughUtc);       // microseconds survive the round trip
        Assert.Equal([(2601240, 325, 2)], range.Ask!.BestFirst());
        var update = Assert.Single(range.Updates);
        Assert.Equal((DhanDepth200Kinds.Change, 3L), (update.Kind, update.Seq));
        Assert.Equal([2601230], update.PricesPaise);
    }

    private static Task<string> Scalar(TradingDbContext db, string sql) => db.Database.SqlQueryRaw<string>(sql).SingleAsync();
}
