using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AlgoTrading.IntegrationTests;

/// <summary>
/// The footprint's trades table on a real TimescaleDB: the migration makes it a
/// hypertable of one-day chunks that compress, a batch posted twice is stored
/// once, and the "one instrument, one minute" read and the day's counts (whose
/// conditional sums the unit tests' in-memory database cannot translate the way
/// PostgreSQL does) give the same answers once the day's chunk is compressed.
/// </summary>
public sealed class DhanTradesStoreTests
{
    private const long Future = 58875;
    private static readonly DateOnly Session = new(2026, 12, 7);
    private static readonly DateTime Open = new(2026, 12, 7, 3, 45, 0, DateTimeKind.Utc);   // 09:15 IST

    [TimescaleFact]
    public async Task Packets_round_trip_through_a_compressed_one_day_chunk()
    {
        var admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENFNO_TEST_TIMESCALE")) { Database = "postgres", Pooling = false };
        var name = $"trades_test_{Guid.NewGuid():N}";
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
                WHERE hypertable_name = 'dhan_trade_packets'
                """));

            var store = new DhanTradesStore(db);
            var batch = new DhanTradesBatch(Session, "NIFTY-Dec2026-FUT", "NSE_FNO", Future,
            [
                // Connection 1 opens on the day so far, trades once, then a packet that
                // carried four lots' worth as one delta, then Dhan drops it.
                new(Open, "snapshot", 1, 1, Code: 8, Price: 2601230, Quantity: 75, TradeTime: 1796615100,
                    TradeUtc: Open, Volume: 1000, AvgPrice: 2600900, BuyQuantity: 41000, SellQuantity: 39000,
                    Bid: 2601220, BidQuantity: 150, Ask: 2601240, AskQuantity: 75),
                new(Open.AddMilliseconds(180.5), "trade", 2, 1, Code: 8, Price: 2601240, Quantity: 75, TradeTime: 1796615100,
                    TradeUtc: Open, Volume: 1075, VolumeDelta: 75, PriorBid: 2601220, PriorAsk: 2601240,
                    Bid: 2601230, BidQuantity: 75, Ask: 2601250, AskQuantity: 300),
                new(Open.AddSeconds(1), "trade", 3, 1, Code: 8, Price: 2601220, Quantity: 75, TradeTime: 1796615101,
                    TradeUtc: Open.AddSeconds(1), Volume: 1400, VolumeDelta: 325, PriorBid: 2601230, PriorAsk: 2601250),
                new(Open.AddSeconds(2), "disconnect", 4, 1, Code: 50, Raw: Convert.ToBase64String(new byte[10]), Reason: 807,
                    Note: "disconnected: access token expired"),
                // Connection 2: a fresh snapshot (no delta across the gap), then a trade.
                new(Open.AddSeconds(30), "snapshot", 5, 2, Code: 8, Price: 2601300, Quantity: 75, Volume: 1500),
                new(Open.AddSeconds(31), "trade", 6, 2, Code: 4, Price: 2601310, Quantity: 75, Volume: 1575, VolumeDelta: 75,
                    PriorBid: 2601290, PriorAsk: 2601310),
            ]);

            Assert.Equal(6, await store.StoreAsync(batch));
            Assert.Equal(0, await store.StoreAsync(batch));     // posted again: nothing new

            await AssertTheDayAsync(store);
            Assert.True((await store.ChunkSizesAsync()).Single().TotalBytes > 0);

            // The same reads on the compressed chunk.
            await db.Database.ExecuteSqlRawAsync("SELECT compress_chunk(c) FROM show_chunks('dhan_trade_packets') c");
            db.ChangeTracker.Clear();
            await AssertTheDayAsync(store);
            var chunk = (await store.ChunkSizesAsync()).Single();
            Assert.True(chunk.Compressed);
            Assert.True(chunk.BeforeCompressionBytes > 0);
            Assert.Equal(DateOnly.FromDateTime(Open), DateOnly.FromDateTime(chunk.DayStartUtc));
            Assert.Equal(Future, await store.LatestSecurityIdAsync());
        }
        finally
        {
            await Execute($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    private static async Task AssertTheDayAsync(DhanTradesStore store)
    {
        // One minute of one instrument, in the order the packets came.
        var minute = await store.ReadAsync(Future, Open.AddMilliseconds(-1), Open.AddMinutes(1), maxRows: 100);
        Assert.False(minute.Truncated);
        Assert.Equal([1L, 2, 3, 4, 5, 6], minute.Rows.Select(r => r.Seq));
        var trade = minute.Rows[1];
        Assert.Equal(Open.AddMilliseconds(180.5), trade.ReceivedUtc);              // microseconds survive the round trip
        Assert.Equal((2601240, 75, 75L, 2601220, 2601240), (trade.LastPricePaise!.Value, trade.LastQuantity!.Value, trade.VolumeDelta!.Value, trade.PriorBidPaise!.Value, trade.PriorAskPaise!.Value));
        var disconnect = minute.Rows[3];
        Assert.Equal((DhanTradePacketKinds.Disconnect, (short?)50, (int?)807, 10), (disconnect.Kind, disconnect.ResponseCode, disconnect.ReasonCode, disconnect.Raw!.Length));

        var page = await store.ReadAsync(Future, Open.AddMilliseconds(-1), Open.AddMinutes(1), maxRows: 2);
        Assert.True(page.Truncated);
        Assert.Equal([1L, 2], page.Rows.Select(r => r.Seq));

        var day = Assert.Single(await store.CountsAsync(Session));
        Assert.Equal([("disconnect", 1), ("snapshot", 2), ("trade", 3)],
            day.Rows.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => (r.Key, r.Value)));
        Assert.Equal((Open, Open.AddSeconds(31), (long?)1575), (day.FirstUtc, day.LastUtc, day.LastVolume));
        Assert.Equal((475L, 1, 325L, 0), (day.VolumePlaced, day.MergedPackets, day.MergedVolume, day.UnplacedTrades));
        Assert.Equal("NIFTY-Dec2026-FUT", day.Symbol);

        // The footprint's reads: the session's snapshot and trade rows with only its
        // columns, the days with rows from the hypertable's chunks, the day's contracts.
        var (rows, truncated) = await store.FootprintRowsAsync(Future, Session, Open.AddMinutes(1));
        Assert.False(truncated);
        Assert.Equal([1L, 2, 3, 5, 6], rows.Select(r => r.Seq));
        Assert.Equal((2601240, 75L, 2601220, 2601240), (rows[1].PricePaise!.Value, rows[1].VolumeDelta!.Value, rows[1].PriorBidPaise!.Value, rows[1].PriorAskPaise!.Value));
        Assert.Equal([Session], await store.SessionsAsync());
        var contract = Assert.Single(await store.ContractsOnAsync(Session));
        Assert.Equal((Future, "NIFTY-Dec2026-FUT", 6), (contract.SecurityId, contract.Symbol, contract.Rows));
        var footprint = DhanFootprint.Build(rows, new DhanFootprintOptions(1, 100, IstTime.StartOfDayUtc(Session), IstTime.StartOfDayUtc(Session.AddDays(1)), Open));
        Assert.Equal((475L, 1_100L, 1_000L), (footprint.Totals.Placed, footprint.Totals.Unplaced, footprint.Totals.UnplacedAtStart));
    }

    private static Task<string> Scalar(TradingDbContext db, string sql) => db.Database.SqlQueryRaw<string>(sql).SingleAsync();
}
