using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AlgoTrading.IntegrationTests;

/// <summary>
/// The US stocks tables on a real TimescaleDB: the migration makes the bars a
/// hypertable of one-day chunks that compress, a night stored twice (or by a
/// second process in the same minute) is merged rather than doubled, and the
/// reads and the size query still work once the night's chunk is compressed.
/// </summary>
public sealed class DhanGlobalStoreTests
{
    private static readonly DateOnly Session = new(2026, 12, 3);
    private static readonly DateTime Minute = new(2026, 12, 3, 20, 23, 0, DateTimeKind.Utc);    // 01:53 IST on the 4th
    private static readonly DateTime Now = new(2026, 12, 3, 20, 30, 0, DateTimeKind.Utc);

    [TimescaleFact]
    public async Task A_night_round_trips_through_a_compressed_one_day_chunk()
    {
        var admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENFNO_TEST_TIMESCALE")) { Database = "postgres", Pooling = false };
        var name = $"global_test_{Guid.NewGuid():N}";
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
                WHERE hypertable_name = 'dhan_global_bars'
                """));

            var store = new DhanGlobalStore(db);
            var batch = new DhanGlobalBatch(Session,
            [
                new(10009619, "SPY", Minute, 738.50m, 739.00m, 738.20m, 738.687m, 25_844_603, 3, Minute.AddSeconds(51), Minute.AddMilliseconds(52_400)),
                new(10009619, "SPY", Minute.AddMinutes(1), 738.70m, 738.90m, 738.60m, 738.80m, 25_850_000, 2, Minute.AddSeconds(119), Minute.AddMilliseconds(119_600)),
                new(10005221, "INDY", Minute, 47.065m, 47.065m, 47.057m, 47.057m, 109_591, 2, Minute.AddSeconds(49), Minute.AddSeconds(50)),
            ],
            [
                new(10009619, "SPY", PrevClose: 738.86m, Open: 733.10m, High: 740.735m, Low: 732.98m, Close: 738.80m,
                    FirstTradeUtc: new DateTime(2026, 12, 3, 14, 30, 0, DateTimeKind.Utc), LastTradeUtc: Minute.AddSeconds(119), DayVolume: 25_850_000,
                    UpperCircuit: 960.518m, LowerCircuit: 517.202m, High52Week: 781.62m, Low52Week: 629.28m, TradeTimeReading: "ist"),
                new(10005221, "INDY", PrevClose: 47.28m, Close: 47.057m, LastTradeUtc: Minute.AddSeconds(49)),
            ]);

            Assert.Equal((3, 2), await store.StoreAsync(batch, Now));
            Assert.Equal((3, 2), await store.StoreAsync(batch, Now));       // posted again: merged, nothing doubled

            // A second process that saw only the end of the first minute.
            await store.StoreAsync(new DhanGlobalBatch(Session,
                [new(10009619, "SPY", Minute, 738.90m, 739.40m, 738.90m, 739.30m, 25_846_000, 1, Minute.AddSeconds(58), Minute.AddMilliseconds(58_300))], null), Now);

            await AssertTheNightAsync(store);
            Assert.True((await store.ChunkSizesAsync()).Single().TotalBytes > 0);

            // The same reads on the compressed chunk.
            await db.Database.ExecuteSqlRawAsync("SELECT compress_chunk(c) FROM show_chunks('dhan_global_bars') c");
            db.ChangeTracker.Clear();
            await AssertTheNightAsync(store);
            var chunk = (await store.ChunkSizesAsync()).Single();
            Assert.True(chunk.Compressed);
            Assert.True(chunk.BeforeCompressionBytes > 0);
            Assert.Equal(DateOnly.FromDateTime(Minute), DateOnly.FromDateTime(chunk.DayStartUtc));
        }
        finally
        {
            await Execute($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    private static async Task AssertTheNightAsync(DhanGlobalStore store)
    {
        var counts = await store.CountsAsync(Session);
        Assert.Equal((3, 2, 2), (counts.Bars, counts.Listings, counts.Sessions));

        var bars = await store.BarsAsync("SPY", Session);
        Assert.Equal(2, bars.Count);
        Assert.Equal((738.50m, 739.40m, 738.20m, 739.30m), (bars[0].Open, bars[0].High, bars[0].Low, bars[0].Close));
        Assert.Equal(Minute.AddMilliseconds(58_300), bars[0].LastReceivedUtc);     // the later trade's arrival, to the microsecond

        var spy = (await store.SessionsAsync(Session)).Single(s => s.Ticker == "SPY");
        Assert.Equal((738.86m, 738.80m, 960.518m, "ist"), (spy.PrevClose!.Value, spy.Close!.Value, spy.UpperCircuit!.Value, spy.TradeTimeReading));
        Assert.Equal(DhanGlobalRoles.UsContext, spy.Role);
        var indy = (await store.SessionsAsync(Session)).Single(s => s.Ticker == "INDY");
        Assert.Equal((DhanGlobalRoles.IndiaFund, DhanGlobalCatalogue.Nifty50), (indy.Role, indy.NseSymbol));
    }

    private static Task<string> Scalar(TradingDbContext db, string sql) => db.Database.SqlQueryRaw<string>(sql).SingleAsync();
}
