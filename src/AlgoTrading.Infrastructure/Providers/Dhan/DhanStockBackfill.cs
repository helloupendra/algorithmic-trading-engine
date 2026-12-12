using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

// The five-year backfill of the F&O stocks (owner, 7 Dec 2026: five years of stock
// and expired stock option minutes for backtests). Two parts, oldest first:
//
//  1. Each stock's own 1-minute candles into `candles` (NSE:<NAME>-EQ, "1", dhan),
//     89 days a request: about 21 requests a stock.
//  2. Its expired options, ATM-3 to ATM+3, calls and puts, nearest and next
//     monthly expiry, 1-minute bars with OI, into option_contract_bars under the
//     contract's own symbol. Two calendar days a request, so 14 requests a stock
//     a window and an expiry; a stock whose ATM call and put both answer nothing
//     (no options listed yet, or not served) is not asked for its wings.
//
// Oldest first because Dhan's five years are counted back from today: its oldest
// day moves forward a day every day, and the newest days wait without loss.
//
// It runs only off-hours (not from 08:30 to 16:00 IST on a trading day), within its
// own share of the account's daily quota, and behind every other caller at the
// rate gate. Progress lives in system_settings (the window it has finished, the
// day's count), so a restart or a deploy resumes where it stopped. Inside a window,
// a unit is skipped when its bars are stored or Dhan answered it with none
// (dhan_empty_answers), so a window cut short asks only for what it has not asked.

/// <summary>Where the backfill has got to, kept in system_settings so a restart resumes.</summary>
public sealed class DhanStockBackfillCursor
{
    public const string SettingKey = "dhan.stock-backfill.cursor";

    public const string PausedKey = "dhan.stock-backfill.paused";

    /// <summary>The newest day whose candles every stock has, as far as Dhan had them.</summary>
    public DateOnly? CandlesDoneThrough { get; set; }

    /// <summary>The end of the newest option window finished for <see cref="Codes"/>.</summary>
    public DateOnly? OptionsDoneThrough { get; set; }

    /// <summary>The expiry codes the option cursor holds for ("1,2"); another set starts the options again from the oldest window.</summary>
    public string Codes { get; set; } = string.Empty;

    /// <summary>The IST day <see cref="RequestsThatDay"/> counts.</summary>
    public DateOnly? CountDay { get; set; }

    /// <summary>The backfill's own Dhan requests on <see cref="CountDay"/>.</summary>
    public long RequestsThatDay { get; set; }

    /// <summary>The first day of the option window kept open because units of it failed even when asked once more.</summary>
    public DateOnly? HeldFrom { get; set; }

    /// <summary>Rounds in a row that ended on <see cref="HeldFrom"/> with units still failing.</summary>
    public int HeldRounds { get; set; }

    /// <summary>The held window is asked again from this time; no request goes out before it.</summary>
    public DateTime? HeldUntilUtc { get; set; }

    public static DhanStockBackfillCursor Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new DhanStockBackfillCursor();
        try
        {
            return JsonSerializer.Deserialize<DhanStockBackfillCursor>(json) ?? new DhanStockBackfillCursor();
        }
        catch (JsonException)
        {
            return new DhanStockBackfillCursor();
        }
    }

    public string Write()
    {
        lock (this) return JsonSerializer.Serialize(this);
    }

    /// <summary>The option cursor, or null when it was kept for another set of expiry codes.</summary>
    public DateOnly? OptionsDoneThroughFor(string codes) => Codes == codes ? OptionsDoneThrough : null;

    /// <summary>The backfill's requests on <paramref name="day"/>: zero once the day has changed.</summary>
    public long RequestsOn(DateOnly day) => CountDay == day ? RequestsThatDay : 0;

    /// <summary>
    /// Whether an option window that ended with <paramref name="stillFailing"/> units
    /// failing even when asked once more stays open until <paramref name="untilUtc"/>,
    /// so a later round asks them again instead of the cursor passing their days.
    /// After <paramref name="maxRounds"/> such rounds in a row it is let go, done
    /// without them, so one unit that always fails cannot stop the backfill.
    /// </summary>
    public bool HoldOpen(DateOnly windowFrom, int stillFailing, int maxRounds, DateTime untilUtc)
    {
        if (stillFailing > 0)
        {
            HeldRounds = HeldFrom == windowFrom ? HeldRounds + 1 : 1;
            HeldFrom = windowFrom;
            if (HeldRounds < maxRounds)
            {
                HeldUntilUtc = untilUtc;
                return true;
            }
        }

        HeldFrom = null;
        HeldRounds = 0;
        HeldUntilUtc = null;
        return false;
    }

    public void Count(DateOnly day, long requests)
    {
        lock (this)
        {
            if (CountDay != day)
            {
                CountDay = day;
                RequestsThatDay = 0;
            }

            RequestsThatDay += requests;
        }
    }
}

/// <summary>The backfill's progress for the status endpoint (a singleton).</summary>
public sealed class DhanStockBackfillState
{
    private const int MaxErrors = 50;

    private readonly object _lock = new();
    private readonly ConcurrentQueue<object> _errors = new();
    private readonly TimeProvider _time;
    private DhanStockBackfillCursor _cursor = new();
    private long _candleRows, _optionRows, _requests, _unitsEmpty, _unitsStored, _unitsFailed;
    private long _windowRequests, _windowsMeasured;
    private long _compressedRows, _compressedBytes;

    public DhanStockBackfillState(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>off, paused, waiting, planning, candles, options, caught-up, failed.</summary>
    public string Status { get; private set; } = "off";

    public string? Message { get; private set; }

    public DateTime? NextRunUtc { get; private set; }

    public DateTime? StartedUtc { get; private set; }

    public DateOnly? From { get; private set; }

    public DateOnly? To { get; private set; }

    public int Stocks { get; private set; }

    public IReadOnlyList<string> StocksWithoutId { get; private set; } = [];

    public int TradingDays { get; private set; }

    public int CandleWindowsTotal { get; private set; }

    public int CandleWindowsDone { get; private set; }

    public string? CandleStock { get; private set; }

    public int OptionWindowsTotal { get; private set; }

    public int OptionWindowsDone { get; private set; }

    public (DateOnly From, DateOnly To)? Window { get; private set; }

    public int WindowUnits { get; private set; }

    public int WindowUnitsDone { get; private set; }

    public IReadOnlyList<int> Codes { get; private set; } = [];

    public int Offsets { get; private set; }

    internal void Set(string status, string? message = null, DateTime? nextRunUtc = null)
    {
        Status = status;
        Message = message;
        NextRunUtc = nextRunUtc;
    }

    internal void Planned(DateOnly from, DateOnly to, int stocks, IReadOnlyList<string> withoutId, int tradingDays,
        int candleWindows, int optionWindows, IReadOnlyList<int> codes, int offsets, DhanStockBackfillCursor cursor)
    {
        StartedUtc ??= _time.GetUtcNow().UtcDateTime;
        From = from;
        To = to;
        Stocks = stocks;
        StocksWithoutId = withoutId;
        TradingDays = tradingDays;
        CandleWindowsTotal = candleWindows;
        OptionWindowsTotal = optionWindows;
        Codes = codes;
        Offsets = offsets;
        Cursor(cursor);
    }

    internal void Cursor(DhanStockBackfillCursor cursor)
    {
        lock (_lock) _cursor = DhanStockBackfillCursor.Read(cursor.Write());
    }

    internal void CandleProgress(string stock, int windowsDone)
    {
        CandleStock = stock;
        CandleWindowsDone = windowsDone;
    }

    internal void OptionProgress(int windowsDone, (DateOnly From, DateOnly To)? window, int units)
    {
        OptionWindowsDone = windowsDone;
        Window = window;
        WindowUnits = units;
        WindowUnitsDone = 0;
    }

    internal void Requests(long n) => Interlocked.Add(ref _requests, n);

    internal void CandleRows(long n) => Interlocked.Add(ref _candleRows, n);

    internal void UnitDone(long rows, bool empty)
    {
        Interlocked.Add(ref _optionRows, rows);
        Interlocked.Increment(ref empty ? ref _unitsEmpty : ref _unitsStored);
        lock (_lock) WindowUnitsDone++;
    }

    internal void UnitFailed(DhanStockOptionUnit unit, string message)
    {
        Interlocked.Increment(ref _unitsFailed);
        Error($"{unit.Stock.Name} code {unit.ExpiryCode} {unit.From:yyyy-MM-dd}..{unit.To:yyyy-MM-dd}", message);
    }

    internal void Error(string what, string message)
    {
        _errors.Enqueue(new { what, message, atUtc = _time.GetUtcNow().UtcDateTime });
        while (_errors.Count > MaxErrors) _errors.TryDequeue(out _);
    }

    /// <summary>A finished window's requests, for the estimate of what the rest will cost.</summary>
    internal void WindowMeasured(long requests)
    {
        Interlocked.Add(ref _windowRequests, requests);
        Interlocked.Increment(ref _windowsMeasured);
    }

    /// <summary>Rows and bytes of chunks the backfill compressed: the measured cost of a stored row.</summary>
    internal void Compressed(long rows, long bytes)
    {
        Interlocked.Add(ref _compressedRows, rows);
        Interlocked.Add(ref _compressedBytes, bytes);
    }

    /// <summary>Requests a window costs: measured once a window has finished, else the most it can cost.</summary>
    public double RequestsPerWindow()
    {
        long measured = Interlocked.Read(ref _windowsMeasured);
        return measured > 0
            ? (double)Interlocked.Read(ref _windowRequests) / measured
            : Stocks * Math.Max(1, Codes.Count) * (2.0 + 4 * Offsets);
    }

    public object View(int requestsPerDay, DhanRequestCount processToday, int quotaPerDay)
    {
        DhanStockBackfillCursor cursor;
        lock (_lock) cursor = DhanStockBackfillCursor.Read(_cursor.Write());
        var today = IstTime.DateOf(_time.GetUtcNow().UtcDateTime);

        int candlesLeft = Math.Max(0, CandleWindowsTotal - CandleWindowsDone);
        int optionsLeft = Math.Max(0, OptionWindowsTotal - OptionWindowsDone);
        double requestsLeft = candlesLeft + optionsLeft * RequestsPerWindow();
        double days = requestsPerDay > 0 ? requestsLeft / requestsPerDay : double.NaN;
        long compressedRows = Interlocked.Read(ref _compressedRows);
        long compressedBytes = Interlocked.Read(ref _compressedBytes);
        double? bytesPerRow = compressedRows > 0 ? Math.Round((double)compressedBytes / compressedRows, 1) : null;

        return new
        {
            status = Status,
            message = Message,
            nextRunUtc = NextRunUtc,
            startedUtc = StartedUtc,
            range = new { from = From, to = To, tradingDays = TradingDays },
            stocks = Stocks,
            stocksWithoutDhanId = StocksWithoutId,
            expiryCodes = Codes,
            strikesEachSide = Offsets,
            cursor = new { candlesDoneThrough = cursor.CandlesDoneThrough, optionsDoneThrough = cursor.OptionsDoneThrough, codes = cursor.Codes, heldFrom = cursor.HeldFrom, heldRounds = cursor.HeldRounds, heldUntilUtc = cursor.HeldUntilUtc },
            candles = new { windowsTotal = CandleWindowsTotal, windowsDone = CandleWindowsDone, stock = CandleStock, rowsInserted = Interlocked.Read(ref _candleRows) },
            options = new
            {
                windowsTotal = OptionWindowsTotal,
                windowsDone = OptionWindowsDone,
                window = Window is { } w ? new { from = w.From, to = w.To, units = WindowUnits, unitsDone = WindowUnitsDone } : null,
                unitsStored = Interlocked.Read(ref _unitsStored),
                unitsWithoutOptions = Interlocked.Read(ref _unitsEmpty),
                unitsFailed = Interlocked.Read(ref _unitsFailed),
                rowsInserted = Interlocked.Read(ref _optionRows),
                compressedRows,
                compressedBytes,
                bytesPerRowCompressed = bytesPerRow,
            },
            requests = new
            {
                sinceStart = Interlocked.Read(ref _requests),
                backfillToday = cursor.RequestsOn(today),
                backfillPerDay = requestsPerDay,
                processToday,
                quotaPerDay,
            },
            estimate = new
            {
                requestsPerWindow = Math.Round(RequestsPerWindow()),
                measuredWindows = Interlocked.Read(ref _windowsMeasured),
                requestsLeft = Math.Round(requestsLeft),
                daysLeft = double.IsFinite(days) ? Math.Round(days, 1) : (double?)null,
                finishesAroundIst = double.IsFinite(days) ? today.AddDays((int)Math.Ceiling(days)) : (DateOnly?)null,
            },
            errors = _errors.ToArray(),
        };
    }
}

/// <summary>The backfill's reads and writes. Scoped.</summary>
public sealed class DhanStockBackfillStore
{
    /// <summary>Rows per INSERT into candles.</summary>
    private const int CandleBatch = 20_000;

    private readonly TradingDbContext _db;

    public DhanStockBackfillStore(TradingDbContext db) => _db = db;

    /// <summary>The F&amp;O stocks with an NSE cash id at Dhan, by name; and those without one.</summary>
    public async Task<(IReadOnlyList<DhanBackfillStock> Stocks, IReadOnlyList<string> WithoutId)> StocksAsync(DateOnly today, CancellationToken cancellationToken)
    {
        var names = (await DhanFnoStocks.NamesAsync(_db, today, cancellationToken)).Order(StringComparer.Ordinal).ToList();
        var equity = names.Select(DhanFnoStocks.EquitySymbol).ToList();
        var ids = new Dictionary<string, DhanInstrument>(StringComparer.Ordinal);
        foreach (var row in await _db.InstrumentVendorSymbols.AsNoTracking()
                     .Where(v => v.ProviderKey == DhanProvider.Key && equity.Contains(v.CanonicalSymbol))
                     .Select(v => new { v.CanonicalSymbol, v.VendorSymbol })
                     .ToListAsync(cancellationToken))
        {
            if (DhanFnoStocks.NameOf(row.CanonicalSymbol) is { } name &&
                DhanInstrument.Parse(row.VendorSymbol) is { Segment: DhanInstruments.NseEquity } dhan)
            {
                ids.TryAdd(name, dhan);
            }
        }

        return (names.Where(ids.ContainsKey).Select(n => new DhanBackfillStock(n, ids[n])).ToList(),
                names.Where(n => !ids.ContainsKey(n)).ToList());
    }

    /// <summary>The monthly expiries of the stocks' listed options, by month: the exchange's own dates for the months still trading.</summary>
    public async Task<IReadOnlyDictionary<(int Year, int Month), DateOnly>> ListedExpiriesAsync(IReadOnlyList<string> stocks, CancellationToken cancellationToken)
    {
        var dates = await _db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && (i.OptionType == "CE" || i.OptionType == "PE") && i.ExpiryDate != null && stocks.Contains(i.Underlying))
            .Select(i => i.ExpiryDate!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
        return dates
            .GroupBy(d => (d.Year, d.Month))
            .ToDictionary(g => g.Key, g => g.Max());
    }

    /// <summary>The IST days in [from, to] a symbol has 1-minute candles for.</summary>
    public async Task<HashSet<DateOnly>> CandleDaysAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        if (!_db.Database.IsNpgsql())
        {
            var fromUtc = IstTime.StartOfDayUtc(from);
            var toUtc = IstTime.StartOfDayUtc(to.AddDays(1));
            return (await _db.Candles.AsNoTracking()
                    .Where(c => c.Symbol == symbol && c.Resolution == DhanStockOptionHistory.CandleResolution && c.TimeStampUtc >= fromUtc && c.TimeStampUtc < toUtc)
                    .Select(c => c.TimeStampUtc)
                    .ToListAsync(cancellationToken))
                .Select(IstTime.DateOf)
                .ToHashSet();
        }

        var days = await _db.Database.SqlQueryRaw<DateOnly>(
                """
                SELECT DISTINCT ("TimeStampUtc" AT TIME ZONE 'Asia/Kolkata')::date AS "Value"
                FROM candles
                WHERE "Symbol" = @symbol AND "Resolution" = @resolution AND "TimeStampUtc" >= @fromUtc AND "TimeStampUtc" < @toUtc
                """,
                new NpgsqlParameter("symbol", symbol),
                new NpgsqlParameter("resolution", DhanStockOptionHistory.CandleResolution),
                new NpgsqlParameter("fromUtc", IstTime.StartOfDayUtc(from)),
                new NpgsqlParameter("toUtc", IstTime.StartOfDayUtc(to.AddDays(1))))
            .ToListAsync(cancellationToken);
        return days.ToHashSet();
    }

    /// <summary>Inserts candles a symbol does not have yet; a bar already stored (the live feed's, FYERS's) is kept. Returns the rows inserted.</summary>
    public async Task<int> InsertCandlesAsync(string symbol, IReadOnlyList<AlgoTrading.Application.Providers.ProviderHistoryBar> bars, CancellationToken cancellationToken)
    {
        var rows = bars.GroupBy(b => b.TimestampUtc).Select(g => g.Last()).OrderBy(b => b.TimestampUtc).ToList();
        if (rows.Count == 0) return 0;

        if (!_db.Database.IsNpgsql())
        {
            var have = (await _db.Candles.AsNoTracking()
                    .Where(c => c.Symbol == symbol && c.Resolution == DhanStockOptionHistory.CandleResolution)
                    .Select(c => c.TimeStampUtc).ToListAsync(cancellationToken))
                .ToHashSet();
            var fresh = rows.Where(r => have.Add(r.TimestampUtc)).Select(r => new Candle
            {
                Symbol = symbol,
                Resolution = DhanStockOptionHistory.CandleResolution,
                TimeStampUtc = r.TimestampUtc,
                Open = r.Open,
                High = r.High,
                Low = r.Low,
                Close = r.Close,
                Volume = (long)r.Volume,
                SourceKey = DhanProvider.Key,
            }).ToList();
            _db.Candles.AddRange(fresh);
            await _db.SaveChangesAsync(cancellationToken);
            _db.ChangeTracker.Clear();
            return fresh.Count;
        }

        int inserted = 0;
        foreach (var batch in rows.Chunk(CandleBatch))
        {
            inserted += await _db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO candles ("Symbol", "Resolution", "TimeStampUtc", "Open", "High", "Low", "Close", "Volume", "SourceKey")
                SELECT * FROM unnest(@symbol, @resolution, @start, @open, @high, @low, @close, @volume, @source)
                ON CONFLICT ("Symbol", "Resolution", "TimeStampUtc") DO NOTHING
                """,
                new object[]
                {
                    Array("symbol", NpgsqlDbType.Text, batch.Select(_ => symbol).ToArray()),
                    Array("resolution", NpgsqlDbType.Text, batch.Select(_ => DhanStockOptionHistory.CandleResolution).ToArray()),
                    Array("start", NpgsqlDbType.TimestampTz, batch.Select(r => DateTime.SpecifyKind(r.TimestampUtc, DateTimeKind.Utc)).ToArray()),
                    Array("open", NpgsqlDbType.Numeric, batch.Select(r => r.Open).ToArray()),
                    Array("high", NpgsqlDbType.Numeric, batch.Select(r => r.High).ToArray()),
                    Array("low", NpgsqlDbType.Numeric, batch.Select(r => r.Low).ToArray()),
                    Array("close", NpgsqlDbType.Numeric, batch.Select(r => r.Close).ToArray()),
                    Array("volume", NpgsqlDbType.Bigint, batch.Select(r => (long)r.Volume).ToArray()),
                    Array("source", NpgsqlDbType.Text, batch.Select(_ => DhanProvider.Key).ToArray()),
                },
                cancellationToken);
        }

        return inserted;
    }

    /// <summary>(stock, expiry, day) for every stock-option contract with 1-minute bars on the given IST days.</summary>
    public async Task<HashSet<(string Stock, DateOnly Expiry, DateOnly Day)>> PresentAsync(IReadOnlyList<DateOnly> days, CancellationToken cancellationToken)
    {
        var present = new HashSet<(string, DateOnly, DateOnly)>();
        foreach (var day in days)
        {
            var from = IstTime.StartOfDayUtc(day);
            var to = IstTime.StartOfDayUtc(day.AddDays(1));
            foreach (var row in await _db.OptionContractBars.AsNoTracking()
                         .Where(b => b.BarStartUtc >= from && b.BarStartUtc < to && b.Resolution == DhanStockOptionHistory.OptionResolution)
                         .Select(b => new { b.Underlying, b.ExpiryDate })
                         .Distinct()
                         .ToListAsync(cancellationToken))
            {
                present.Add((row.Underlying, row.ExpiryDate, day));
            }
        }

        return present;
    }

    /// <summary>One unit's rows in one statement, so a unit is stored whole or not at all.</summary>
    public Task<int> InsertOptionBarsAsync(IReadOnlyList<OptionContractBar> rows, CancellationToken cancellationToken) =>
        OptionContractBarWriter.InsertAsync(_db, rows, int.MaxValue, cancellationToken);

    /// <summary>(stock and code, day) pairs Dhan answered with no bars on the given days, asked once the day was over.</summary>
    public Task<HashSet<(string Key, DateOnly Day)>> EmptyAsync(IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken) =>
        DhanEmptyAnswerLog.FinalAsync(_db, DhanEmptyAnswerLog.StockBackfill, days, DhanStockBackfillPlan.DueUtc, cancellationToken);

    /// <summary>Keeps the days of a unit Dhan answered with no bars, so they are not asked again.</summary>
    public Task AddEmptyAsync(DhanStockOptionUnit unit, IReadOnlyCollection<DateOnly> days, DateTime askedUtc, CancellationToken cancellationToken)
    {
        string key = DhanEmptyAnswerLog.BackfillKey(unit.Stock.Name, unit.ExpiryCode);
        return DhanEmptyAnswerLog.AddAsync(_db, DhanEmptyAnswerLog.StockBackfill, days.Select(d => (key, d)).ToList(), askedUtc, cancellationToken);
    }

    /// <summary>
    /// Compresses the option_contract_bars chunks of [from, to] (IST days) that are
    /// not compressed yet, one statement each, and answers their stored rows and
    /// bytes. The compression policy would otherwise pack the backfill's weeks
    /// at its next run, which can fall in market hours.
    /// </summary>
    public async Task<(long Rows, long Bytes)> CompressAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        if (!_db.Database.IsNpgsql()) return (0, 0);

        // The NSE session (03:45 to 10:15 UTC) lies inside one UTC day's chunk.
        var fromUtc = DateTime.SpecifyKind(from.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        var toUtc = DateTime.SpecifyKind(to.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        var chunks = await _db.Database.SqlQueryRaw<string>(
                """
                SELECT format('%I.%I', chunk_schema, chunk_name) AS "Value"
                FROM timescaledb_information.chunks
                WHERE hypertable_name = 'option_contract_bars' AND range_start >= @fromUtc AND range_end <= @toUtc
                """,
                new NpgsqlParameter("fromUtc", fromUtc),
                new NpgsqlParameter("toUtc", toUtc))
            .ToListAsync(cancellationToken);

        long rows = 0, bytes = 0;
        foreach (var chunk in chunks)
        {
            // The name came from TimescaleDB's own catalogue, quoted by format('%I').
            string countSql = "SELECT count(*) AS \"Value\" FROM " + chunk;
            long count = await _db.Database.SqlQueryRaw<long>(countSql).SingleAsync(cancellationToken);
            await _db.Database.ExecuteSqlRawAsync(
                "SELECT compress_chunk(@chunk::regclass, if_not_compressed => true)",
                new object[] { new NpgsqlParameter("chunk", chunk) },
                cancellationToken);
            long after = await _db.Database.SqlQueryRaw<long>(
                    """
                    SELECT coalesce(sum(after_compression_total_bytes), 0)::bigint AS "Value"
                    FROM chunk_compression_stats('option_contract_bars')
                    WHERE format('%I.%I', chunk_schema, chunk_name) = @chunk
                    """,
                    new NpgsqlParameter("chunk", chunk))
                .SingleAsync(cancellationToken);
            rows += count;
            bytes += after;
        }

        return (rows, bytes);
    }

    public async Task<DhanStockBackfillCursor> LoadCursorAsync(CancellationToken cancellationToken)
    {
        var row = await _db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == DhanStockBackfillCursor.SettingKey, cancellationToken);
        return DhanStockBackfillCursor.Read(row?.Value);
    }

    public Task SaveCursorAsync(DhanStockBackfillCursor cursor, CancellationToken cancellationToken) =>
        SetAsync(DhanStockBackfillCursor.SettingKey, cursor.Write(), "the stock backfill's progress", cancellationToken);

    public async Task<bool> PausedAsync(CancellationToken cancellationToken) =>
        await _db.SystemSettings.AsNoTracking().AnyAsync(s => s.Key == DhanStockBackfillCursor.PausedKey && s.Value == "true", cancellationToken);

    public Task SetPausedAsync(bool paused, string? by, CancellationToken cancellationToken) =>
        SetAsync(DhanStockBackfillCursor.PausedKey, paused ? "true" : "false", by, cancellationToken);

    private async Task SetAsync(string key, string value, string? reason, CancellationToken cancellationToken)
    {
        var row = await _db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (row is null)
        {
            row = new SystemSetting { Key = key };
            _db.SystemSettings.Add(row);
        }

        row.Value = value;
        row.Reason = reason;
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        _db.ChangeTracker.Clear();
    }

    private static NpgsqlParameter Array<T>(string name, NpgsqlDbType type, T[] values) =>
        new(name, NpgsqlDbType.Array | type) { Value = values };
}

/// <summary>
/// Runs the backfill while <see cref="DhanStockBackfillSettings.Enabled"/> is on
/// and it is not paused: off-hours, within its daily share, oldest first, then
/// keeps it current a day at a time.
/// </summary>
public sealed class DhanStockBackfillWorker : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A window's failed units are asked once more this long after its other units:
    /// Dhan's throttling (DH-904) comes in bursts that can outlast a unit's retries.
    /// </summary>
    internal static readonly TimeSpan RetryFailedAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A window whose units still fail after that is kept open and asked again this
    /// long later: on 12 Dec 2026 three units of 22 Jul 2022 failed twice with DH-904
    /// and the window was passed without them.
    /// </summary>
    internal static readonly TimeSpan HoldFailedFor = TimeSpan.FromMinutes(15);

    /// <summary>Rounds a window is kept open for units that keep failing before it is done without them.</summary>
    internal const int MaxHeldRounds = 3;

    /// <summary>Chunks newer than this are left to the compression policy: the evening's bar pull still writes them.</summary>
    private static readonly TimeSpan CompressOlderThan = TimeSpan.FromDays(4);

    private readonly IServiceScopeFactory _scopes;
    private readonly IMarketSessionService _sessions;
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly DhanRateGate _gate;
    private readonly DhanStockBackfillState _state;
    private readonly ILogger<DhanStockBackfillWorker> _logger;
    private readonly TimeProvider _time;

    private DateOnly _plannedOn;
    private Plan? _plan;

    public DhanStockBackfillWorker(
        IServiceScopeFactory scopes,
        IMarketSessionService sessions,
        IOptionsMonitor<DhanSettings> settings,
        DhanRateGate gate,
        DhanStockBackfillState state,
        ILogger<DhanStockBackfillWorker> logger,
        TimeProvider? time = null)
    {
        _scopes = scopes;
        _sessions = sessions;
        _settings = settings;
        _gate = gate;
        _state = state;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    private sealed record Plan(
        DateOnly From,
        DateOnly To,
        IReadOnlyList<DhanBackfillStock> Stocks,
        IReadOnlyList<DateOnly> TradingDays,
        Func<DateOnly, int, DateOnly> ExpiryOn,
        IReadOnlyList<(DateOnly From, DateOnly To)> Windows);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(CheckEvery, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (DhanApiException ex) when (ex.StopsEverything)
            {
                _state.Set("waiting", $"Dhan refused the account ({ex.Message}); tried again in 30 minutes.", Now() + TimeSpan.FromMinutes(30));
                await Wait(TimeSpan.FromMinutes(30), stoppingToken);
                continue;
            }
            catch (Exception ex)
            {
                // A round that could not run is tried again at the next check; it never stops the loop.
                _logger.LogWarning(ex, "Dhan stock backfill: the round could not run.");
                _state.Set("failed", ex.Message, Now() + CheckEvery);
                _state.Error("round", ex.Message);
            }

            await Wait(CheckEvery, stoppingToken);
        }
    }

    private static async Task Wait(TimeSpan span, CancellationToken stoppingToken)
    {
        try { await Task.Delay(span, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    /// <summary>Why the backfill may not send a request now, and until when; null when it may.</summary>
    private (string Why, DateTime Until)? Stop(DhanStockBackfillCursor cursor)
    {
        var settings = _settings.CurrentValue;
        var now = Now();
        if (DhanStockBackfillClock.ArchiveQuietUntil(now, settings.StockBackfill.ArchiveQuietFromIst, settings.StockBackfill.ArchiveQuietUntilIst) is { } archive)
            return ("the morning's Drive archive and database backup: resumes after them", archive);

        if (DhanStockBackfillClock.QuietUntil(now, Session, settings.StockBackfill.QuietFromIst, settings.StockBackfill.QuietUntilIst) is { } quiet)
            return ("market hours: resumes after the close", quiet);

        var today = IstTime.DateOf(now);
        if (!DhanStockBackfillClock.WithinBudget(cursor.RequestsOn(today), settings.StockBackfill.RequestsPerDay, _gate.Today().Total, settings.DataRequestsPerDay))
            return ("today's share of the Dhan quota is used: resumes after midnight IST", IstTime.StartOfDayUtc(today.AddDays(1)));

        if (cursor.HeldUntilUtc is { } held && now < held)
            return ($"units of the window from {cursor.HeldFrom:yyyy-MM-dd} failed even when asked once more: asked again then (round {cursor.HeldRounds + 1} of {MaxHeldRounds})", held);

        return null;
    }

    private async Task TickAsync(CancellationToken stoppingToken)
    {
        var settings = _settings.CurrentValue.StockBackfill;
        if (!settings.Enabled)
        {
            _state.Set("off", "Off until DHAN_STOCK_BACKFILL_ENABLED=true.");
            return;
        }

        await using var scope = _scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<DhanStockBackfillStore>();
        if (await store.PausedAsync(stoppingToken))
        {
            _state.Set("paused", "Paused from the console; POST /api/Dhan/stock-backfill/resume to go on.");
            return;
        }

        var cursor = await store.LoadCursorAsync(stoppingToken);
        if (Stop(cursor) is { } stop)
        {
            _state.Set("waiting", stop.Why, stop.Until);
            return;
        }

        var today = IstTime.DateOf(Now());
        if (_plan is null || _plannedOn != today)
        {
            _state.Set("planning", "Reading the stocks, the exchange's calendar and the expiries.");
            _plan = await PlanAsync(scope.ServiceProvider, settings, today, stoppingToken);
            _plannedOn = today;
        }

        var plan = _plan;
        string codes = string.Join(",", settings.ExpiryCodeList);
        var candleStart = CandleStart(plan, cursor);
        int candleWindows = settings.Candles && candleStart <= plan.To ? plan.Stocks.Count * CandleWindows(candleStart, plan.To).Count : 0;
        _state.Planned(plan.From, plan.To, plan.Stocks.Count, _state.StocksWithoutId, plan.TradingDays.Count, candleWindows,
            plan.Windows.Count, settings.ExpiryCodeList, Math.Clamp(settings.StrikesEachSide, 0, DhanStockOptionHistory.MaxStrikeOffset), cursor);

        if (settings.Candles && (cursor.CandlesDoneThrough is not { } candlesThrough || candlesThrough < plan.To))
        {
            if (!await CandlesAsync(scope.ServiceProvider, plan, cursor, stoppingToken)) return;
        }

        await OptionsAsync(plan, settings, codes, cursor, stoppingToken);
    }

    private async Task<Plan> PlanAsync(IServiceProvider services, DhanStockBackfillSettings settings, DateOnly today, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<DhanStockBackfillStore>();
        var importer = services.GetRequiredService<DhanOptionHistoryImporter>();

        // Dhan's five years end at today's date five years ago; the day itself answered nothing on 7 Dec 2026.
        var from = today.AddYears(-Math.Clamp(settings.Years, 1, 5)).AddDays(1);
        var to = today.AddDays(-1);

        var (stocks, withoutId) = await store.StocksAsync(today, cancellationToken);
        _state.Planned(from, to, stocks.Count, withoutId, 0, 0, 0, settings.ExpiryCodeList, settings.StrikesEachSide, new DhanStockBackfillCursor());

        // The exchange's own calendar: NIFTY's daily bars, holidays and special sessions included.
        var tradingDays = await importer.TradingDaysAsync("NIFTY", from, to, cancellationToken);
        _state.Requests(Math.Max(1, (int)Math.Ceiling((to.DayNumber - from.DayNumber + 1) / 365.0)));
        var trading = tradingDays.ToHashSet();
        var lastKnown = tradingDays.Count > 0 ? tradingDays[^1] : to;
        var listed = await store.ListedExpiriesAsync(stocks.Select(s => s.Name).ToList(), cancellationToken);

        var monthly = new ConcurrentDictionary<(int, int), DateOnly>();
        DateOnly Monthly(int year, int month) => monthly.GetOrAdd((year, month), key =>
        {
            var lastOfMonth = new DateOnly(key.Item1, key.Item2, 1).AddMonths(1).AddDays(-1);
            // Months the calendar has not reached yet: the listed contracts' own date.
            if (lastOfMonth > lastKnown && listed.TryGetValue(key, out var listedExpiry)) return listedExpiry;
            return DhanStockOptionHistory.MonthlyExpiry(key.Item1, key.Item2,
                d => d <= lastKnown ? trading.Contains(d) : d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
        });

        var plan = new Plan(from, to, stocks, tradingDays, (day, code) => DhanStockOptionHistory.ExpiryOn(day, code, Monthly),
            DhanStockOptionHistory.Windows(tradingDays));
        _logger.LogInformation(
            "Dhan stock backfill planned: {Stocks} F&O stocks ({WithoutId} without a Dhan id), {From:yyyy-MM-dd}..{To:yyyy-MM-dd}, {Days} trading days, {Windows} option windows.",
            stocks.Count, withoutId.Count, from, to, tradingDays.Count, plan.Windows.Count);
        return plan;
    }

    private static DateOnly CandleStart(Plan plan, DhanStockBackfillCursor cursor) =>
        cursor.CandlesDoneThrough is { } through && through >= plan.From ? through.AddDays(1) : plan.From;

    private static IReadOnlyList<(DateTime FromUtc, DateTime ToUtc)> CandleWindows(DateOnly from, DateOnly to) =>
        DhanHistory.Windows(IstTime.StartOfDayUtc(from), IstTime.StartOfDayUtc(to.AddDays(1)), intraday: true).ToList();

    /// <summary>Every stock's candles through the plan's end. False when it had to stop before the end.</summary>
    private async Task<bool> CandlesAsync(IServiceProvider services, Plan plan, DhanStockBackfillCursor cursor, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<DhanStockBackfillStore>();
        var api = services.GetRequiredService<DhanApiClient>();
        var start = CandleStart(plan, cursor);
        var windows = CandleWindows(start, plan.To);
        int done = 0;
        _state.Set("candles", $"The stocks' 1-minute candles from {start:yyyy-MM-dd}.");

        foreach (var stock in plan.Stocks)
        {
            string symbol = DhanFnoStocks.EquitySymbol(stock.Name);
            var stored = await store.CandleDaysAsync(symbol, start, plan.To, cancellationToken);
            foreach (var (fromUtc, toUtc) in windows)
            {
                done++;
                var fromDay = IstTime.DateOf(fromUtc);
                var toDay = IstTime.DateOf(toUtc.AddTicks(-1));
                if (DhanStockBackfillPlan.CandleWindowComplete(plan.TradingDays, stored, fromDay, toDay)) continue;
                if (Stop(cursor) is { } stop)
                {
                    await store.SaveCursorAsync(cursor, CancellationToken.None);
                    _state.Cursor(cursor);
                    _state.Set("waiting", stop.Why, stop.Until);
                    return false;
                }

                var instrument = stock.Equity with { InstrumentType = "EQUITY" };
                using var document = await FetchAsync(api, "/charts/intraday", DhanHistory.IntradayRequest(instrument, "1", fromUtc, toUtc), cursor, cancellationToken);
                var bars = DhanHistory.Parse(document.RootElement, fromUtc, toUtc, intraday: true)
                    .Where(b => DhanStockOptionHistory.InCandleSession(b.TimestampUtc))
                    .ToList();
                _state.CandleRows(await store.InsertCandlesAsync(symbol, bars, cancellationToken));
            }

            _state.CandleProgress(stock.Name, done);
            await store.SaveCursorAsync(cursor, CancellationToken.None);
            _state.Cursor(cursor);
        }

        cursor.CandlesDoneThrough = plan.To;
        await store.SaveCursorAsync(cursor, CancellationToken.None);
        _state.Cursor(cursor);
        _logger.LogInformation("Dhan stock backfill: candles of {Stocks} stocks stored through {To:yyyy-MM-dd}.", plan.Stocks.Count, plan.To);
        return true;
    }

    private async Task OptionsAsync(Plan plan, DhanStockBackfillSettings settings, string codes, DhanStockBackfillCursor cursor, CancellationToken stoppingToken)
    {
        var codeList = settings.ExpiryCodeList;
        if (codeList.Count == 0)
        {
            _state.Set("off", "No expiry code configured (Dhan:StockBackfill:ExpiryCodes).");
            return;
        }

        var series = DhanStockOptionHistory.Series(settings.StrikesEachSide);
        var windows = DhanStockBackfillPlan.WindowsAfter(plan.TradingDays, cursor.OptionsDoneThroughFor(codes));
        int windowsDone = Math.Max(0, plan.Windows.Count - windows.Count);
        _state.OptionProgress(windowsDone, null, 0);

        foreach (var window in windows)
        {
            if (Stop(cursor) is { } stop)
            {
                _state.Set("waiting", stop.Why, stop.Until);
                return;
            }

            _state.Set("options", $"Expired options of {window.From:yyyy-MM-dd}..{window.To:yyyy-MM-dd}.");
            var days = plan.TradingDays.Where(d => d >= window.From && d <= window.To).ToList();
            IReadOnlyList<DhanStockOptionUnit> units;
            await using (var scope = _scopes.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<DhanStockBackfillStore>();
                var present = await store.PresentAsync(days, stoppingToken);
                var empty = await store.EmptyAsync(days, stoppingToken);
                units = DhanStockBackfillPlan.Units(window, days, codeList, plan.Stocks, plan.ExpiryOn, present, empty);
            }

            _state.OptionProgress(windowsDone, window, units.Count);
            long requestsBefore = Interlocked.Read(ref _sent);
            bool stopped = false;
            var failed = new ConcurrentQueue<DhanStockOptionUnit>();
            using var halt = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

            try
            {
                await Parallel.ForEachAsync(
                    units,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(settings.Lanes, 1, 4), CancellationToken = halt.Token },
                    async (unit, token) =>
                    {
                        if (Stop(cursor) is not null)
                        {
                            stopped = true;
                            halt.Cancel();
                            return;
                        }

                        try
                        {
                            await StoreUnitAsync(unit, series, plan.ExpiryOn, cursor, token);
                        }
                        catch (DhanApiException ex) when (ex.StopsEverything)
                        {
                            stopped = true;
                            _state.UnitFailed(unit, ex.Message);
                            halt.Cancel();
                            throw;
                        }
                        catch (Exception) when (!token.IsCancellationRequested)
                        {
                            // Asked once more after the window's other units.
                            failed.Enqueue(unit);
                        }
                    });
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested && stopped)
            {
                // Stopped for market hours or the day's budget, after the units in flight.
            }
            finally
            {
                await using var scope = _scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<DhanStockBackfillStore>().SaveCursorAsync(cursor, CancellationToken.None);
                _state.Cursor(cursor);
            }

            if (stopped || stoppingToken.IsCancellationRequested)
            {
                if (Stop(cursor) is { } why) _state.Set("waiting", why.Why, why.Until);
                return;
            }

            int stillFailing = 0;
            if (!failed.IsEmpty)
            {
                if (await RetryFailedAsync(window, failed, series, plan.ExpiryOn, cursor, stoppingToken) is not { } left)
                {
                    // Stopped before the retries were done: the window is not marked done, so
                    // the next run asks again for what it lacks and skips what it has.
                    if (Stop(cursor) is { } why) _state.Set("waiting", why.Why, why.Until);
                    return;
                }

                stillFailing = left;
            }

            if (cursor.HoldOpen(window.From, stillFailing, MaxHeldRounds, Now() + HoldFailedFor))
            {
                // Not done either: after the wait the next round asks again for what the
                // window lacks, which is only the units that failed.
                await using (var scope = _scopes.CreateAsyncScope())
                    await scope.ServiceProvider.GetRequiredService<DhanStockBackfillStore>().SaveCursorAsync(cursor, CancellationToken.None);
                _state.Cursor(cursor);
                _logger.LogWarning(
                    "Dhan stock backfill: {Failing} unit(s) of {From:yyyy-MM-dd}..{To:yyyy-MM-dd} failed even when asked once more; the window stays open and they are asked again in {Minutes:0} min (round {Round} of {Rounds}).",
                    stillFailing, window.From, window.To, HoldFailedFor.TotalMinutes, cursor.HeldRounds + 1, MaxHeldRounds);
                if (Stop(cursor) is { } why) _state.Set("waiting", why.Why, why.Until);
                return;
            }

            if (stillFailing > 0)
            {
                _logger.LogWarning(
                    "Dhan stock backfill: {Failing} unit(s) of {From:yyyy-MM-dd}..{To:yyyy-MM-dd} still failed after {Rounds} rounds; the window is done without them (listed under errors).",
                    stillFailing, window.From, window.To, MaxHeldRounds);
            }

            _state.WindowMeasured(Interlocked.Read(ref _sent) - requestsBefore);
            await using (var scope = _scopes.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<DhanStockBackfillStore>();
                if (IstTime.StartOfDayUtc(window.To.AddDays(1)) < Now() - CompressOlderThan)
                {
                    try
                    {
                        var (rows, bytes) = await store.CompressAsync(window.From, window.To, stoppingToken);
                        _state.Compressed(rows, bytes);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        // Left to the compression policy.
                        _state.Error($"compress {window.From:yyyy-MM-dd}..{window.To:yyyy-MM-dd}", ex.Message);
                    }
                }

                cursor.OptionsDoneThrough = window.To;
                cursor.Codes = codes;
                await store.SaveCursorAsync(cursor, CancellationToken.None);
                _state.Cursor(cursor);
            }

            windowsDone++;
            _state.OptionProgress(windowsDone, null, 0);
        }

        _state.Set("caught-up", $"Stored through {plan.To:yyyy-MM-dd}; the next day is asked for after midnight IST.",
            IstTime.StartOfDayUtc(IstTime.DateOf(Now()).AddDays(1)));
    }

    // Every request this process's backfill sent: a window's cost is the difference across it.
    private long _sent;

    /// <summary>One unit fetched and stored in one statement; the days it answered with no bars kept apart.</summary>
    private async Task StoreUnitAsync(
        DhanStockOptionUnit unit,
        IReadOnlyList<(int Offset, string OptionType)> series,
        Func<DateOnly, int, DateOnly> expiryOn,
        DhanStockBackfillCursor cursor,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var api = scope.ServiceProvider.GetRequiredService<DhanApiClient>();
        var store = scope.ServiceProvider.GetRequiredService<DhanStockBackfillStore>();
        var asked = Now();
        var rows = await FetchUnitAsync(api, unit, series, expiryOn, cursor, cancellationToken);
        int inserted = rows.Count == 0 ? 0 : await store.InsertOptionBarsAsync(rows, CancellationToken.None);
        await store.AddEmptyAsync(unit, DhanStockBackfillPlan.EmptyDays(unit, rows), asked, CancellationToken.None);
        _state.UnitDone(inserted, rows.Count == 0);
    }

    /// <summary>
    /// The window's failed units once more, one at a time, a minute after the rest.
    /// A unit that fails again is listed under errors. Answers how many failed
    /// again; null when market hours, the day's share or shutdown stopped it first.
    /// </summary>
    private async Task<int?> RetryFailedAsync(
        (DateOnly From, DateOnly To) window,
        IReadOnlyCollection<DhanStockOptionUnit> failed,
        IReadOnlyList<(int Offset, string OptionType)> series,
        Func<DateOnly, int, DateOnly> expiryOn,
        DhanStockBackfillCursor cursor,
        CancellationToken stoppingToken)
    {
        _state.Set("options", $"Expired options of {window.From:yyyy-MM-dd}..{window.To:yyyy-MM-dd}: {failed.Count} unit(s) asked once more.");
        try { await Task.Delay(RetryFailedAfter, _time, stoppingToken); }
        catch (OperationCanceledException) { return null; }

        int failedAgain = 0;
        foreach (var unit in failed)
        {
            if (Stop(cursor) is not null || stoppingToken.IsCancellationRequested) return null;
            try
            {
                await StoreUnitAsync(unit, series, expiryOn, cursor, stoppingToken);
            }
            catch (DhanApiException ex) when (ex.StopsEverything)
            {
                _state.UnitFailed(unit, ex.Message);
                throw;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                failedAgain++;
                _state.UnitFailed(unit, ex.Message);
                _logger.LogWarning("Dhan stock backfill {Stock} code {Code} {From:yyyy-MM-dd}..{To:yyyy-MM-dd} failed twice: {Message}",
                    unit.Stock.Name, unit.ExpiryCode, unit.From, unit.To, ex.Message);
            }
        }

        return failedAgain;
    }

    private Task<List<OptionContractBar>> FetchUnitAsync(
        DhanApiClient api,
        DhanStockOptionUnit unit,
        IReadOnlyList<(int Offset, string OptionType)> series,
        Func<DateOnly, int, DateOnly> expiryOn,
        DhanStockBackfillCursor cursor,
        CancellationToken cancellationToken) =>
        FetchUnitAsync((body, token) => FetchAsync(api, DhanRollingOptions.Path, body, cursor, token), unit, series, expiryOn, cancellationToken);

    /// <summary>
    /// One unit: ATM call and put first; the wings only when either answered bars.
    /// A stock with neither had no options listed that day (or Dhan has none of
    /// them): on 7 Dec 2026 JIOFIN, before its F&amp;O listing, answered all 14
    /// series empty, while RELIANCE's damaged pre-bonus days answered an ATM put.
    /// </summary>
    internal static async Task<List<OptionContractBar>> FetchUnitAsync(
        Func<object, CancellationToken, Task<JsonDocument>> post,
        DhanStockOptionUnit unit,
        IReadOnlyList<(int Offset, string OptionType)> series,
        Func<DateOnly, int, DateOnly> expiryOn,
        CancellationToken cancellationToken)
    {
        var rows = new List<OptionContractBar>();
        bool any = false;
        for (int i = 0; i < series.Count; i++)
        {
            if (i == 2 && !any) break;
            var (offset, type) = series[i];
            using var document = await post(
                DhanStockOptionHistory.Request(unit.Stock.Equity, unit.ExpiryCode, offset, type, unit.From, unit.To), cancellationToken);
            var bars = DhanStockOptionHistory.Parse(document.RootElement, unit.Stock.Name, unit.ExpiryCode, offset, type, unit.From, unit.To,
                day => expiryOn(day, unit.ExpiryCode));
            any |= bars.Count > 0;
            rows.AddRange(bars);
        }

        // One row per contract and minute: offsets never share a strike in the same
        // minute, but a repeat in one statement must not reach the database twice.
        return rows.GroupBy(r => (r.Symbol, r.BarStartUtc)).Select(g => g.First()).ToList();
    }

    /// <summary>One request through the rate gate behind the desk's own, retried with the importer's backoff.</summary>
    private async Task<JsonDocument> FetchAsync(DhanApiClient api, string path, object body, DhanStockBackfillCursor cursor, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            Count(cursor);
            try
            {
                return await api.PostInBackgroundAsync(path, body, DhanRateClass.Data, cancellationToken);
            }
            catch (Exception ex) when (attempt < DhanOptionHistoryImporter.Backoff.Length && DhanOptionHistoryImporter.IsTransient(ex, cancellationToken))
            {
                await Task.Delay(DhanOptionHistoryImporter.Backoff[attempt], _time, cancellationToken);
            }
        }
    }

    private void Count(DhanStockBackfillCursor cursor)
    {
        lock (cursor) cursor.Count(IstTime.DateOf(Now()), 1);
        Interlocked.Increment(ref _sent);
        _state.Requests(1);
    }

    private DhanSessionDay Session(DateOnly day)
    {
        var info = _sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
        return new DhanSessionDay(info.IsTradingDay, info.SessionOpenUtc, info.SessionCloseUtc);
    }
}
