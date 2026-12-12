using AlgoTrading.Application.Providers;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AlgoTrading.IntegrationTests;

/// <summary>
/// The five-year stock backfill's database work on a real TimescaleDB: the
/// stocks and their Dhan cash ids, the candles' raw insert against the unique
/// index, the stored-day reads the resume rule uses, the option bars into
/// option_contract_bars, the compression of a finished window with its
/// measured rows and bytes, the stored-contracts read on the compressed chunk, a
/// repeat insert into it, the cursor and pause kept in system_settings, and the
/// answers with no bars kept in dhan_empty_answers.
/// </summary>
public sealed class DhanStockBackfillStoreTests
{
    private static readonly DateOnly Day = new(2021, 12, 9);
    private static readonly DateOnly Expiry = new(2021, 12, 30);
    private static readonly DateTime Open = new(2021, 12, 9, 3, 45, 0, DateTimeKind.Utc);    // 09:15 IST

    [TimescaleFact]
    public async Task A_window_is_stored_once_compressed_and_resumed()
    {
        var admin = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENFNO_TEST_TIMESCALE")) { Database = "postgres", Pooling = false };
        var name = $"stock_backfill_test_{Guid.NewGuid():N}";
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
            var store = new DhanStockBackfillStore(db);

            // The F&O stocks: a listed future names the stock; its cash id comes from the vendor map.
            db.Instruments.AddRange(
                Instrument("NSE:TCS26DECFUT", "TCS", "FUT", new DateOnly(2026, 12, 29)),
                Instrument("NSE:INFY26DECFUT", "INFY", "FUT", new DateOnly(2026, 12, 29)),
                Instrument("NSE:TCS26DEC3200CE", "TCS", "CE", new DateOnly(2026, 12, 29)),
                Instrument("NSE:TCS27JAN3200CE", "TCS", "CE", new DateOnly(2027, 1, 26)));
            db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = DhanProvider.Key, CanonicalSymbol = "NSE:TCS-EQ", VendorSymbol = "NSE_EQ:11536:EQUITY" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var (stocks, withoutId) = await store.StocksAsync(new DateOnly(2026, 12, 7), default);
            Assert.Equal(("TCS", "NSE_EQ", 11536L), (stocks.Single().Name, stocks.Single().Equity.Segment, stocks.Single().Equity.SecurityId));
            Assert.Equal(new[] { "INFY" }, withoutId);
            var listed = await store.ListedExpiriesAsync(["TCS"], default);
            Assert.Equal(new DateOnly(2027, 1, 26), listed[(2027, 1)]);

            // Candles: a second insert of the same minutes adds nothing.
            var candles = new[]
            {
                new ProviderHistoryBar { TimestampUtc = Open, Open = 3612.5m, High = 3620m, Low = 3610m, Close = 3611.85m, Volume = 12_345 },
                new ProviderHistoryBar { TimestampUtc = Open.AddMinutes(1), Open = 3611.85m, High = 3615m, Low = 3609m, Close = 3613m, Volume = 6_789 },
            };
            Assert.Equal(2, await store.InsertCandlesAsync("NSE:TCS-EQ", candles, default));
            Assert.Equal(0, await store.InsertCandlesAsync("NSE:TCS-EQ", candles, default));
            Assert.Equal(new[] { Day }, await store.CandleDaysAsync("NSE:TCS-EQ", Day, Day.AddDays(1), default));
            var stored = await db.Candles.AsNoTracking().Where(c => c.Symbol == "NSE:TCS-EQ").OrderBy(c => c.TimeStampUtc).ToListAsync();
            Assert.Equal(("1", 3611.85m, 12_345L, "dhan"), (stored[0].Resolution, stored[0].Close, stored[0].Volume, stored[0].SourceKey));

            // Option bars: stored once, read back as present for the stock, expiry and day.
            var rows = new[] { Bar(Open, 3600, "CE", 45.5m), Bar(Open.AddMinutes(1), 3600, "CE", 46m), Bar(Open, 3600, "PE", 30m) };
            Assert.Equal(3, await store.InsertOptionBarsAsync(rows, default));
            Assert.Equal(0, await store.InsertOptionBarsAsync(rows, default));
            Assert.Equal(new[] { ("TCS", Expiry, Day) }, await store.PresentAsync([Day, Day.AddDays(1)], default));

            // The finished window is compressed, and its rows and bytes measured.
            var (compressedRows, bytes) = await store.CompressAsync(Day, Day, default);
            Assert.Equal(3, compressedRows);
            Assert.True(bytes > 0);
            Assert.Equal("1", await Scalar(db, """
                SELECT count(*)::text AS "Value" FROM timescaledb_information.chunks
                WHERE hypertable_name = 'option_contract_bars' AND is_compressed
                """));

            // The evening pull's read of the contracts a day already holds works on a
            // compressed chunk the IST day covers only part of (TimescaleDB 2.28 could
            // not plan the varchar DISTINCT there).
            Assert.Equal(
                new[] { "NSE:TCS21DEC3600CE", "NSE:TCS21DEC3600PE" },
                (await OptionContractBarWriter.StoredSymbolsAsync(db, Day, DhanStockOptionHistory.OptionResolution, default)).Order(StringComparer.Ordinal));

            // A unit asked again later writes only what is new, into the compressed chunk.
            Assert.Equal(1, await store.InsertOptionBarsAsync([.. rows, Bar(Open.AddMinutes(2), 3600, "CE", 47m)], default));
            Assert.Equal(new[] { ("TCS", Expiry, Day) }, await store.PresentAsync([Day], default));

            // Answers with no bars: the backfill's TCS code 2 on both days of its window,
            // asked on 8 Dec 2026; the evening pull's 3700 call, asked at 11:15 IST that
            // day, before its bars were due at 15:50.
            var dueThatEvening = new DateTime(2021, 12, 9, 10, 20, 0, DateTimeKind.Utc);
            await store.AddEmptyAsync(new DhanStockOptionUnit(stocks.Single(), 2, Day, Day.AddDays(1)), [Day, Day.AddDays(1)],
                new DateTime(2026, 12, 7, 20, 30, 0, DateTimeKind.Utc), default);
            await DhanEmptyAnswerLog.AddAsync(db, DhanEmptyAnswerLog.StockOptionBars, [("NSE:TCS21DEC3700CE", Day)], Open.AddHours(2), default);

            // The cursor and the pause survive a new context, as across a restart.
            var cursor = new DhanStockBackfillCursor { CandlesDoneThrough = Day, OptionsDoneThrough = Day, Codes = "1,2" };
            cursor.Count(Day, 42);
            await store.SaveCursorAsync(cursor, default);
            await store.SetPausedAsync(true, "test", default);
            await using var again = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection.ConnectionString).Options);
            var reread = new DhanStockBackfillStore(again);
            var loaded = await reread.LoadCursorAsync(default);
            Assert.Equal((Day, Day, "1,2", 42L), (loaded.CandlesDoneThrough, loaded.OptionsDoneThrough, loaded.Codes, loaded.RequestsOn(Day)));
            Assert.True(await reread.PausedAsync(default));
            await reread.SetPausedAsync(false, "test", default);
            Assert.False(await store.PausedAsync(default));

            // So do the empty answers. The backfill's are final; the pull's early one is
            // not, until it is asked again after the day was due, which moves its one row.
            Assert.Equal(new[] { ("TCS:2", Day), ("TCS:2", Day.AddDays(1)) }, (await reread.EmptyAsync([Day, Day.AddDays(1)], default)).Order());
            Assert.Empty(await DhanEmptyAnswerLog.FinalAsync(again, DhanEmptyAnswerLog.StockOptionBars, [Day], _ => dueThatEvening, default));
            await DhanEmptyAnswerLog.AddAsync(again, DhanEmptyAnswerLog.StockOptionBars, [("NSE:TCS21DEC3700CE", Day)], dueThatEvening.AddMinutes(5), default);
            Assert.Equal(new[] { ("NSE:TCS21DEC3700CE", Day) }, await DhanEmptyAnswerLog.FinalAsync(again, DhanEmptyAnswerLog.StockOptionBars, [Day], _ => dueThatEvening, default));
            Assert.Equal(3, await again.DhanEmptyAnswers.CountAsync());
        }
        finally
        {
            await Execute($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    private static Instrument Instrument(string symbol, string underlying, string type, DateOnly expiry) => new()
    {
        Symbol = symbol,
        Exchange = "NSE",
        Segment = "NFO",
        InstrumentType = type is "CE" or "PE" ? "OPT" : type,
        OptionType = type is "CE" or "PE" ? type : string.Empty,
        Underlying = underlying,
        ExpiryDate = expiry,
        IsEnabled = true,
    };

    private static OptionContractBar Bar(DateTime startUtc, decimal strike, string type, decimal close) => new()
    {
        Symbol = $"NSE:TCS21DEC{strike:0}{type}",
        Underlying = "TCS",
        ExpiryDate = Expiry,
        Strike = strike,
        OptionType = type,
        Resolution = DhanStockOptionHistory.OptionResolution,
        BarStartUtc = startUtc,
        Open = close,
        High = close,
        Low = close,
        Close = close,
        Volume = 100,
        OpenInterest = 175_000,
        SourceKey = DhanProvider.Key,
    };

    private static Task<string> Scalar(TradingDbContext db, string sql) => db.Database.SqlQueryRaw<string>(sql).SingleAsync();
}
