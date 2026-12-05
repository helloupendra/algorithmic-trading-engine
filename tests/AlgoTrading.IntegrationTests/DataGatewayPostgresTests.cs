using System.Data.Common;
using System.Text.Json;
using AlgoTrading.Api.Services.DataGateway;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Npgsql;

namespace AlgoTrading.IntegrationTests;

/// <summary>
/// The data gateway on a real TimescaleDB with the full migration history: the news search is PostgreSQL's full-text
/// search and the SQL EF writes for it is served by the migration's GIN index; every chain read is a probe of the
/// (underlying, expiry, time) index and never a scan of the 70-million-row table; the call's transaction refuses a write
/// and stops a slow statement; the catalog's own SQL (row estimates, the skip scan of underlyings) runs; and the server
/// answer's sizes are read inside that transaction.
/// </summary>
/// <remarks>
/// The tables here are tiny, where PostgreSQL would rightly scan them, so each plan is asked with sequential scans
/// priced out (<c>enable_seqscan = off</c>): an index that can serve the query is then used, and a "Seq Scan" left in
/// the plan means none can.
/// </remarks>
public sealed class DataGatewayPostgresTests
{
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly DateTime Now = Ist(Today, 12, 0);

    [TimescaleFact]
    public async Task The_gateway_s_queries_use_their_indexes_and_its_transaction_cannot_write_or_run_long()
    {
        var admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENFNO_TEST_TIMESCALE")) { Database = "postgres", Pooling = false };
        var name = $"gateway_test_{Guid.NewGuid():N}";
        await ExecuteAsync(admin.ConnectionString, $"CREATE DATABASE \"{name}\"");
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = name }.ConnectionString;
            var commands = new CommandLog();
            await using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection).AddInterceptors(commands).Options);
            await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS timescaledb");
            await db.Database.MigrateAsync();
            await SeedAsync(db);

            await TheNewsSearchIsFullTextOnItsIndexAsync(db, commands, connection);
            await TheChainIsReadByIndexProbesOnlyAsync(db, commands, connection);
            await TheCallsTransactionRefusesAWriteAndStopsASlowStatementAsync(db);
            await TheCatalogsOwnSqlRunsAsync(db);
            await TheServerAnswersSizesAreReadInTheCallsTransactionAsync(db);
        }
        finally
        {
            await ExecuteAsync(admin.ConnectionString, $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    private static async Task TheNewsSearchIsFullTextOnItsIndexAsync(TradingDbContext db, CommandLog commands, string connection)
    {
        var news = new GatewayNews(db, new DataGatewaySymbols(db));
        async Task<List<string>> Titles(string q)
        {
            var answer = await news.SearchAsync(Query(("q", q)), CancellationToken.None);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(answer.Items, DataGatewayJson.Options));
            return json.RootElement.EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToList();
        }

        // English stemming: "orders" finds "order"; a web search's phrase and exclusion work.
        Assert.Equal(["Reliance Industries wins ₹500 crore order from ONGC"], await Titles("orders"));

        // The SQL EF writes for the match alone (the endpoint adds the dates, which the FirstSeenUtc index could serve
        // instead): its expression is the GIN index's own, so the index serves it.
        commands.Clear();
        Assert.Single(await news.Matching(db.DhanNewsItems, "orders").Select(n => n.Id).ToListAsync());
        var (sql, parameters) = commands.Single(c => c.Sql.Contains("to_tsvector", StringComparison.Ordinal));
        Assert.Contains("IX_dhan_news_items_search", await PlanAsync(connection, sql, parameters));

        Assert.Equal(["Reliance shares slip on a block deal"], await Titles("\"block deal\""));
        Assert.Equal(["Reliance Industries wins ₹500 crore order from ONGC"], await Titles("reliance -block"));
        Assert.Empty(await Titles("merger"));
    }

    private static async Task TheChainIsReadByIndexProbesOnlyAsync(TradingDbContext db, CommandLog commands, string connection)
    {
        var chain = new GatewayOptionChain(db, new OptionChainService(db), new DataGatewaySymbols(db));

        commands.Clear();
        var answer = await chain.ReadAsync(Query(("underlying", "NIFTY"), ("strikes", "2")), CancellationToken.None);
        Assert.Equal(("2026-12-03 11:00", 5), (answer.AsOfIst, answer.Rows));

        // A weekend's question walks back a day at a time; still probes only.
        var sunday = await chain.ReadAsync(Query(Ist(new DateOnly(2026, 12, 6), 10, 0), ("underlying", "NIFTY")), CancellationToken.None);
        Assert.Equal("2026-12-03 11:00", sunday.AsOfIst);

        var reads = commands.Where(c => c.Sql.Contains("option_chain_snapshots", StringComparison.Ordinal)).ToList();
        Assert.True(reads.Count >= 4, $"{reads.Count} chain reads");
        foreach (var (sql, parameters) in reads)
        {
            string plan = await PlanAsync(connection, sql, parameters);
            Assert.DoesNotContain("Seq Scan on option_chain_snapshots", plan);
            Assert.Matches("(ix_chain_underlying_expiry_time|ix_chain_captured_utc)", plan);
        }
    }

    private static async Task TheCallsTransactionRefusesAWriteAndStopsASlowStatementAsync(TradingDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using (await DataGatewayReadScope.BeginAsync(db, statementTimeoutMs: 200, CancellationToken.None))
            {
                var write = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
                    "UPDATE ira_data_tokens SET \"Label\" = 'x'"));
                Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, write.SqlState);
            }

            await using (await DataGatewayReadScope.BeginAsync(db, statementTimeoutMs: 200, CancellationToken.None))
            {
                var slow = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.SqlQueryRaw<string>("SELECT pg_sleep(2)::text AS \"Value\"").ToListAsync());
                Assert.True(DataGatewayReadScope.IsTimeout(slow), slow.ToString());
            }

            // SET LOCAL: the timeout ended with the transaction, and the connection goes back to the pool without it.
            Assert.Equal("0", (await db.Database.SqlQueryRaw<string>("SELECT current_setting('statement_timeout') AS \"Value\"").ToListAsync()).Single());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            db.Database.SetCommandTimeout((int?)null);
        }
    }

    private static async Task TheCatalogsOwnSqlRunsAsync(TradingDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync("ANALYZE dhan_news_items; ANALYZE option_chain_snapshots");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var catalog = new GatewayCatalog(db, cache, new Monitor(new DataGatewayOptions()));
        var answer = await catalog.ReadAsync(Query(), CancellationToken.None);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(answer.Items, DataGatewayJson.Options));
        var endpoints = json.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("endpoint").GetString()!);
        var chain = endpoints["/api/data/option-chain"].GetProperty("coverage");
        Assert.Equal(["BANKNIFTY", "NIFTY"], chain.GetProperty("underlyings").EnumerateArray().Select(u => u.GetString()));
        Assert.Equal(2 * 2 * 21 * 2, chain.GetProperty("approxRows").GetInt64());    // underlyings × captures × strikes × sides
        Assert.Equal(3, endpoints["/api/data/news"].GetProperty("coverage").GetProperty("approxRows").GetInt64());
    }

    /// <summary>
    /// The server answer's database parts (the version, pg_database_size, the largest tables by hypertable_size and
    /// pg_total_relation_size) and the feeds' heartbeats, inside the call's READ ONLY transaction with its timeout.
    /// </summary>
    private static async Task TheServerAnswersSizesAreReadInTheCallsTransactionAsync(TradingDbContext db)
    {
        string state = Directory.CreateTempSubdirectory("gateway-server-").FullName;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var server = new GatewayServer(db, new DeskHost(state, [state], NullLogger<DeskHost>.Instance), cache);
        await db.Database.OpenConnectionAsync();
        try
        {
            DataGatewayAnswer answer;
            await using (await DataGatewayReadScope.BeginAsync(db, statementTimeoutMs: 3000, CancellationToken.None))
            {
                answer = await server.ReadAsync(Query(), CancellationToken.None);
            }

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(answer.Data, DataGatewayJson.Options));
            var database = json.RootElement.GetProperty("database");
            Assert.True(database.ValueKind == JsonValueKind.Object, database.ToString());
            Assert.Contains("TimescaleDB", database.GetProperty("engine").GetString());
            Assert.True(database.GetProperty("sizeGb").GetDecimal() > 0);
            var tables = database.GetProperty("largestTables").EnumerateArray().ToList();
            Assert.Equal(GatewayServer.LargestTables, tables.Count);
            Assert.All(tables, t => Assert.False(string.IsNullOrEmpty(t.GetProperty("table").GetString())));
            Assert.StartsWith("none: ", json.RootElement.GetProperty("feeds").GetString());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            db.Database.SetCommandTimeout((int?)null);
            Directory.Delete(state, recursive: true);
        }
    }

    // ---------------------------------------------------------------- seed

    private static async Task SeedAsync(TradingDbContext db)
    {
        db.Instruments.AddRange(
            new Instrument { Symbol = "NSE:RELIANCE-EQ", Exchange = "NSE", Segment = "CM", InstrumentType = "EQ", IsEnabled = true },
            new Instrument { Symbol = "NSE:NIFTY26D0826000CE", Exchange = "NSE", Segment = "FO", InstrumentType = "CE", OptionType = "CE", Underlying = "NIFTY", StrikePrice = 26000m, ExpiryDate = new DateOnly(2026, 12, 8), IsEnabled = true });

        var published = IstTime.StartOfDayUtc(Today);
        db.DhanNewsItems.AddRange(
            News("Reliance Industries wins ₹500 crore order from ONGC", "The contract is for offshore work.", Ist(Today, 10, 0), published),
            News("Reliance shares slip on a block deal", "About 1.2 crore shares changed hands.", Ist(Today, 11, 30), published),
            News("Infosys signs a deal with a European bank", "A five-year agreement.", Ist(Today, 11, 0), published));

        // NIFTY's 8 Dec chain and BANKNIFTY's, 21 strikes each, at 10:00 and 11:00 IST.
        foreach (var (underlying, centre) in new[] { ("NIFTY", 26000m), ("BANKNIFTY", 59000m) })
        {
            foreach (var at in new[] { Ist(Today, 10, 0), Ist(Today, 11, 0) })
            {
                for (int k = -10; k <= 10; k++)
                {
                    decimal strike = centre + 50m * k;
                    foreach (string side in new[] { "CE", "PE" })
                    {
                        db.OptionChainSnapshots.Add(new OptionChainSnapshot
                        {
                            Underlying = underlying, ExpiryDate = new DateOnly(2026, 12, 8), StrikePrice = strike, OptionType = side,
                            Symbol = $"NSE:{underlying}26D08{strike:0}{side}", CapturedUtc = at, SpotPrice = centre + 10m, SourceKey = "dhan",
                            LastTradedPrice = 100m, PriceChange = 1m, OpenInterest = 100_000 + 1_000 * (k + 10), OpenInterestAtOpen = 90_000,
                            ImpliedVolatility = 12.5m, Delta = side == "CE" ? 0.5m : -0.5m,
                        });
                    }
                }
            }
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static DhanNewsItem News(string title, string summary, DateTime seenUtc, DateTime publishedUtc) => new()
    {
        Title = title, Summary = summary, Sentiment = "neutral", Category = "COMPANIES", Symbol = "RELIANCE", StockName = "Reliance Industries Ltd",
        FirstSeenUtc = seenUtc, PublishedUtc = publishedUtc, PublishedText = IstTime.DateString(publishedUtc), DedupKey = Guid.NewGuid().ToString("N"),
    };

    // ---------------------------------------------------------------- plumbing

    private static DateTime Ist(DateOnly day, int hour, int minute) =>
        new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Utc).AddMinutes(-330);

    private static DataGatewayQuery Query(params (string Name, string Value)[] values) => Query(Now, values);

    private static DataGatewayQuery Query(DateTime nowUtc, params (string Name, string Value)[] values) =>
        new(new QueryCollection(values.ToDictionary(v => v.Name, v => new StringValues(v.Value))), nowUtc);

    /// <summary>The plan of <paramref name="sql"/> with its own parameters, sequential scans priced out.</summary>
    private static async Task<string> PlanAsync(string connectionString, string sql, IReadOnlyList<NpgsqlParameter> parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection)) await off.ExecuteNonQueryAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN " + sql, connection);
        foreach (var p in parameters) explain.Parameters.Add(p.Clone());
        var lines = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync();
        while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        return string.Join('\n', lines);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every query EF sends, with its parameters, so its plan can be asked for afterwards.</summary>
    private sealed class CommandLog : DbCommandInterceptor
    {
        private readonly List<(string Sql, IReadOnlyList<NpgsqlParameter> Parameters)> _commands = [];

        public void Clear()
        {
            lock (_commands) _commands.Clear();
        }

        public IEnumerable<(string Sql, IReadOnlyList<NpgsqlParameter> Parameters)> Where(Func<(string Sql, IReadOnlyList<NpgsqlParameter> Parameters), bool> predicate)
        {
            lock (_commands) return _commands.Where(predicate).ToList();
        }

        public (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) Single(Func<(string Sql, IReadOnlyList<NpgsqlParameter> Parameters), bool> predicate)
        {
            lock (_commands) return _commands.Single(predicate);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var parameters = command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList();
            lock (_commands) _commands.Add((command.CommandText, parameters));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class Monitor(DataGatewayOptions value) : IOptionsMonitor<DataGatewayOptions>
    {
        public DataGatewayOptions CurrentValue => value;
        public DataGatewayOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<DataGatewayOptions, string?> listener) => null;
    }
}
