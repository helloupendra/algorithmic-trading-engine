using AlgoTrading.Api.Services;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace AlgoTrading.IntegrationTests;

/// <summary>
/// The stored-history inventory's SQL on a real PostgreSQL: the skip scan over the candles'
/// unique index lists every (symbol, resolution) in the index's own order, batch after batch;
/// the primary-key range finds the pairs of new candles; a recount replaces a pair's row and
/// removes it once its candles are gone; and the counter, run minute by minute, ends with
/// exactly what the GROUP BY the endpoint used to run per request gives.
/// </summary>
public sealed class CandleCoverageStoreTests
{
    // Monday 14 Dec 2026, 12:00 IST: a weekday session, when only a small table is counted in full.
    private static readonly DateTime MondayNoon = new(2026, 12, 14, 6, 30, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task The_counted_inventory_equals_the_old_group_by()
    {
        var admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(PostgresTheoryAttribute.Variable)) { Database = "postgres", Pooling = false };
        var name = $"candle_coverage_test_{Guid.NewGuid():N}";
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
            var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = name }.ConnectionString;
            var services = new ServiceCollection();
            services.AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection));
            await using var provider = services.BuildServiceProvider();
            await using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var store = new CandleCoverageStore(db);
            var counter = new CandleCoverageService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<CandleCoverageService>.Instance);

            // 31 symbols with four resolutions each ("1" < "15" < "5" < "D" in the index's order), so a
            // full count takes more than one batch of 25, and symbols whose order depends on the collation.
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO candles ("Symbol", "Resolution", "TimeStampUtc", "Open", "High", "Low", "Close", "Volume", "SourceKey")
                SELECT s.symbol, r.resolution, timestamptz '2026-12-11 03:45+00' - (n * r.minutes) * interval '1 minute', 100, 101, 99, 100.5, n, 'test'
                FROM (SELECT 'NSE:STOCK' || lpad(i::text, 2, '0') || '-EQ' AS symbol FROM generate_series(1, 28) i
                      UNION ALL VALUES ('NSE:NIFTY50-INDEX'), ('BSE:SENSEX-INDEX'), ('NSE:M&M-EQ')) s(symbol)
                CROSS JOIN (VALUES ('1', 1), ('5', 5), ('15', 15), ('D', 1440)) r(resolution, minutes)
                CROSS JOIN generate_series(0, 9) n
                """);

            Assert.True(await store.IsSmallAsync(default));

            // The skip scan lists every pair once, in the order PostgreSQL sorts them, in batches.
            var expectedPairs = (await db.Database.SqlQueryRaw<CandleCoverageStore.PairRow>("""
                SELECT DISTINCT "Symbol"::text AS "Symbol", "Resolution"::text AS "Resolution" FROM candles ORDER BY 1, 2
                """).ToListAsync()).Select(p => new CandlePair(p.Symbol, p.Resolution)).ToList();
            Assert.Equal(124, expectedPairs.Count);
            Assert.Equal(expectedPairs, await store.PairsAfterAsync(null, 1_000, default));
            var batched = new List<CandlePair>();
            for (CandlePair? after = null; ;)
            {
                var batch = await store.PairsAfterAsync(after, 7, default);
                if (batch.Count == 0) break;
                batched.AddRange(batch);
                after = batch[^1];
            }
            Assert.Equal(expectedPairs, batched);

            // Before the first count the endpoint has nothing it may serve as the whole inventory.
            Assert.Null(await CandleCoverageStore.ReadAsync(db, default));

            // The first count, then the minute's looks.
            await counter.TickAsync(MondayNoon, default);
            Assert.Equal(await OldGroupByAsync(db), await CountedAsync(db));
            Assert.Equal(124, (await CandleCoverageStore.ReadAsync(db, default))!.Count);
            long firstMax = await store.MaxIdAsync(default);

            // A backfill of older days for one pair, and a pair stored for the first time.
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO candles ("Symbol", "Resolution", "TimeStampUtc", "Open", "High", "Low", "Close", "Volume", "SourceKey")
                SELECT 'NSE:NIFTY50-INDEX', '1', timestamptz '2020-08-03 03:45+00' + n * interval '1 minute', 100, 101, 99, 100.5, 1, 'dhan'
                FROM generate_series(0, 374) n
                UNION ALL
                SELECT 'NSE:INDIAVIX-INDEX', '5', timestamptz '2026-12-11 03:45+00' + n * interval '5 minutes', 13, 13.5, 12.8, 13.1, 0, 'live'
                FROM generate_series(0, 74) n
                """);
            Assert.Equal(
                [new CandlePair("NSE:INDIAVIX-INDEX", "5"), new CandlePair("NSE:NIFTY50-INDEX", "1")],
                (await store.ChangedPairsAsync(firstMax, await store.MaxIdAsync(default), default)).OrderBy(p => p.Symbol, StringComparer.Ordinal));
            await counter.TickAsync(MondayNoon.AddMinutes(1), default);
            Assert.Equal(await OldGroupByAsync(db), await CountedAsync(db));

            // A pair deleted outright: no new Id shows it, so it stays until the night's count.
            await db.Database.ExecuteSqlRawAsync("""DELETE FROM candles WHERE "Symbol" = 'NSE:M&M-EQ' AND "Resolution" = 'D'""");
            await counter.TickAsync(MondayNoon.AddMinutes(2), default);
            Assert.Contains(await CountedAsync(db), c => c.Symbol == "NSE:M&M-EQ" && c.Resolution == "D");
            await counter.TickAsync(new DateTime(2026, 12, 14, 21, 0, 0, DateTimeKind.Utc), default);   // Tue 15 Dec, 02:30 IST
            Assert.Equal(await OldGroupByAsync(db), await CountedAsync(db));

            // A recount of a pair with no candles left removes its row.
            Assert.Equal(0, await store.RecountAsync(new CandlePair("NSE:STOCK01-EQ", "X"), MondayNoon, default));
            await db.Database.ExecuteSqlRawAsync("""DELETE FROM candles WHERE "Symbol" = 'NSE:STOCK01-EQ' AND "Resolution" = '1'""");
            Assert.Equal(0, await store.RecountAsync(new CandlePair("NSE:STOCK01-EQ", "1"), MondayNoon, default));
            Assert.Equal(await OldGroupByAsync(db), await CountedAsync(db));

            // The counter's place is read back by a new context, as after a restart.
            await using var again = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection).Options);
            var state = await new CandleCoverageStore(again).LoadStateAsync(default);
            Assert.True(state.Ready);
            Assert.Equal(await store.MaxIdAsync(default), state.ScannedThroughId);
        }
        finally
        {
            await Execute($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    /// <summary>What GET api/MarketData/coverage computed per request until 12 Dec 2026.</summary>
    private static async Task<List<(string, string, DateTime, DateTime, long)>> OldGroupByAsync(TradingDbContext db) =>
        (await db.Database.SqlQueryRaw<Row>("""
            SELECT "Symbol"::text AS "Symbol", "Resolution"::text AS "Resolution",
                   min("TimeStampUtc") AS "FirstUtc", max("TimeStampUtc") AS "LastUtc", count(*) AS "BarCount"
            FROM candles GROUP BY 1, 2
            """).ToListAsync())
        .Select(r => (r.Symbol, r.Resolution, r.FirstUtc, r.LastUtc, r.BarCount))
        .OrderBy(r => r.Symbol, StringComparer.Ordinal).ThenBy(r => r.Resolution, StringComparer.Ordinal)
        .ToList();

    private static async Task<List<(string Symbol, string Resolution, DateTime, DateTime, long)>> CountedAsync(TradingDbContext db) =>
        (await db.CandleCoverage.AsNoTracking().ToListAsync())
        .Select(c => (c.Symbol, c.Resolution, c.FirstUtc, c.LastUtc, c.BarCount))
        .OrderBy(r => r.Symbol, StringComparer.Ordinal).ThenBy(r => r.Resolution, StringComparer.Ordinal)
        .ToList();

    private sealed class Row
    {
        public string Symbol { get; set; } = string.Empty;
        public string Resolution { get; set; } = string.Empty;
        public DateTime FirstUtc { get; set; }
        public DateTime LastUtc { get; set; }
        public long BarCount { get; set; }
    }

    /// <summary>
    /// The Backtest page's option coverage on a real PostgreSQL: read from the counted
    /// inventory once a full count has finished, from the candles before that, and the
    /// same answer either way.
    /// </summary>
    [PostgresFact]
    public async Task Backtest_option_coverage_from_the_inventory_matches_the_candles()
    {
        var admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(PostgresTheoryAttribute.Variable)) { Database = "postgres", Pooling = false };
        var name = $"option_coverage_test_{Guid.NewGuid():N}";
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
            var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = name }.ConnectionString;
            await using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection).Options);
            await db.Database.EnsureCreatedAsync();

            db.Instruments.Add(new AlgoTrading.Domain.Entities.Instrument { Symbol = "NSE:NIFTY26DEC26000CE", Exchange = "NSE", InstrumentType = "OPTIDX", Underlying = "NIFTY", OptionType = "CE", ExpiryDate = new DateOnly(2026, 12, 29) });
            db.Instruments.Add(new AlgoTrading.Domain.Entities.Instrument { Symbol = "NSE:NIFTY27JAN26000PE", Exchange = "NSE", InstrumentType = "OPTIDX", Underlying = "NIFTY", OptionType = "PE", ExpiryDate = new DateOnly(2027, 1, 26) });
            db.Instruments.Add(new AlgoTrading.Domain.Entities.Instrument { Symbol = "NSE:BANKNIFTY26DEC55000CE", Exchange = "NSE", InstrumentType = "OPTIDX", Underlying = "BANKNIFTY", OptionType = "CE", ExpiryDate = new DateOnly(2026, 12, 29) });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO candles ("Symbol", "Resolution", "TimeStampUtc", "Open", "High", "Low", "Close", "Volume", "SourceKey")
                SELECT s.symbol, r.resolution, s.start + (n * r.minutes) * interval '1 minute', 100, 101, 99, 100.5, n, 'test'
                FROM (VALUES ('NSE:NIFTY26DEC26000CE', timestamptz '2026-12-14 03:45+00'),
                             ('NSE:NIFTY27JAN26000PE', timestamptz '2026-12-15 04:00+00'),
                             ('NSE:BANKNIFTY26DEC55000CE', timestamptz '2026-12-01 03:45+00')) s(symbol, start)
                CROSS JOIN (VALUES ('1', 1), ('5', 5)) r(resolution, minutes)
                CROSS JOIN generate_series(0, 9) n
                """);

            var fromCandles = await BacktestDataService.ReadOptionCoverageAsync(db, "NIFTY", default);

            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO candle_coverage ("Symbol", "Resolution", "FirstUtc", "LastUtc", "BarCount", "CountedUtc")
                SELECT "Symbol", "Resolution", min("TimeStampUtc"), max("TimeStampUtc"), count(*), now() FROM candles GROUP BY 1, 2
                """);
            await new CandleCoverageStore(db).SaveStateAsync(new CandleCoverageState { LastPassStartedUtc = MondayNoon, LastPassCompletedUtc = MondayNoon.AddMinutes(3) }, default);
            // A candle the inventory has not counted yet: the inventory, not the candles, is read now.
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO candles ("Symbol", "Resolution", "TimeStampUtc", "Open", "High", "Low", "Close", "Volume", "SourceKey")
                VALUES ('NSE:NIFTY27JAN26000PE', '1', timestamptz '2026-12-16 09:59+00', 100, 101, 99, 100.5, 1, 'test')
                """);

            var fromInventory = await BacktestDataService.ReadOptionCoverageAsync(db, "NIFTY", default);

            Assert.Equal(2, fromCandles.Symbols);
            Assert.Equal(new DateTime(2026, 12, 14, 3, 45, 0, DateTimeKind.Utc), fromCandles.FirstUtc);
            Assert.Equal(new DateTime(2026, 12, 15, 4, 45, 0, DateTimeKind.Utc), fromCandles.LastUtc);
            Assert.Equal(["2026-12-29", "2027-01-26"], fromCandles.Expiries);
            Assert.Equal((fromCandles.Symbols, fromCandles.FirstUtc, fromCandles.LastUtc), (fromInventory.Symbols, fromInventory.FirstUtc, fromInventory.LastUtc));
            Assert.Equal(fromCandles.Expiries, fromInventory.Expiries);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Execute($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }
}
