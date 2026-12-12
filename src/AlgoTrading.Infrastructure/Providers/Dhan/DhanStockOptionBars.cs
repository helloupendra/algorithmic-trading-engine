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

// After the close: every F&O stock-option contract the chain recorder stored that
// day, its 1-minute bars with open interest from Dhan's intraday history
// (POST /charts/intraday, NSE_FNO, OPTSTK), into option_contract_bars. One data
// call per contract per day, about ten thousand an evening, through the same
// process-wide gate as everything else (five a second per account). A contract
// Dhan answers with no bars (about 1,800 a day) is kept in dhan_empty_answers, so
// neither a later evening nor a restart asks it again.

/// <summary>A stock-option contract recorded in a day's chains, with its Dhan id.</summary>
public sealed record DhanOptionContract(string Symbol, string Underlying, DateOnly Expiry, decimal Strike, string OptionType, DhanInstrument Dhan);

/// <summary>What one day's pull did.</summary>
/// <param name="Contracts">Recorded that day and mapped to a Dhan id.</param>
/// <param name="WithoutId">Recorded that day but with no Dhan id: not asked for.</param>
/// <param name="AlreadyStored">Had bars that day before this pull: not asked for again.</param>
/// <param name="KnownEmpty">Answered with no bars by an earlier pull, after the day's bars were due: not asked for again.</param>
/// <param name="Empty">Dhan answered with no bars.</param>
/// <param name="StoppedBecause">Why the pull ended before the last contract; null when it reached it.</param>
public sealed record DhanBarPullReport(
    DateOnly Day,
    int Contracts,
    int WithoutId,
    int AlreadyStored,
    int KnownEmpty,
    int Pulled,
    int Empty,
    int Failed,
    long Rows,
    int Retries,
    string? StoppedBecause,
    TimeSpan Took)
{
    public bool Finished => StoppedBecause is null;
}

/// <summary>The request and response rules of the bar pull, free of HTTP and the database.</summary>
public static class DhanContractBars
{
    public const string Resolution = "1m";

    /// <summary>One contract's 1-minute bars with OI for one IST day.</summary>
    /// <remarks>
    /// Whole dates, toDate exclusive. A time in toDate is not read reliably: on
    /// 3 Dec 2026, asked for 2 Dec 09:14 to 2 Dec 15:31, Dhan answered nothing,
    /// for an option and for RELIANCE's own cash bars alike; asked for 25 Nov
    /// 09:14 to 2 Dec 15:31 it answered 25 Nov to 1 Dec. Asked for 2 Dec to
    /// 3 Dec it answered 385 bars, 09:15 to 15:39 IST, each with OI.
    /// </remarks>
    public static object Request(DhanInstrument contract, DateOnly day) => new
    {
        securityId = contract.SecurityId.ToString(CultureInfo.InvariantCulture),
        exchangeSegment = contract.Segment,
        instrument = contract.InstrumentType,
        interval = "1",
        oi = true,
        fromDate = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        toDate = day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };

    /// <summary>Dhan's arrays into the contract's bars of <paramref name="day"/> (IST); anything outside it is dropped.</summary>
    public static List<OptionContractBar> Parse(JsonElement root, DhanOptionContract contract, DateOnly day) =>
        DhanHistory.Parse(root, IstTime.StartOfDayUtc(day), IstTime.StartOfDayUtc(day.AddDays(1)), intraday: true)
            .GroupBy(b => b.TimestampUtc)
            .Select(g => g.Last())
            .Select(b => new OptionContractBar
            {
                Symbol = contract.Symbol,
                Underlying = contract.Underlying,
                ExpiryDate = contract.Expiry,
                Strike = decimal.Round(contract.Strike, 2),
                OptionType = contract.OptionType,
                Resolution = Resolution,
                BarStartUtc = DateTime.SpecifyKind(b.TimestampUtc, DateTimeKind.Utc),
                Open = decimal.Round(b.Open, 4),
                High = decimal.Round(b.High, 4),
                Low = decimal.Round(b.Low, 4),
                Close = decimal.Round(b.Close, 4),
                Volume = (long)b.Volume,
                OpenInterest = b.OpenInterest,
                SourceKey = DhanProvider.Key,
            })
            .OrderBy(b => b.BarStartUtc)
            .ToList();
}

/// <summary>One IST day's NSE F&amp;O session, as the bar pull needs it.</summary>
public sealed record DhanSessionDay(bool IsTradingDay, DateTime OpenUtc, DateTime CloseUtc);

/// <summary>The days whose bars are due now, newest first, and when the pull must stop.</summary>
/// <param name="UntilUtc">The quiet time before the next session: a pull still running then stops.</param>
public sealed record DhanBarPlan(IReadOnlyList<DateOnly> Days, DateTime UntilUtc)
{
    public static readonly DhanBarPlan None = new([], DateTime.MinValue);
}

/// <summary>When the bar pull runs. Pure, so the session, holidays and catch-up are pinned by tests.</summary>
public static class DhanStockBarSchedule
{
    /// <summary>
    /// No pull this close to the open: the morning job's warm-ups use the same
    /// data budget from 08:45.
    /// </summary>
    public static readonly TimeSpan QuietBeforeOpen = TimeSpan.FromMinutes(45);

    /// <summary>
    /// When a day's bars are due at Dhan: its close plus <paramref name="afterClose"/>.
    /// No day is pulled before it, and an empty answer given before it is not final.
    /// </summary>
    public static DateTime DueUtc(DhanSessionDay session, TimeSpan afterClose) => session.CloseUtc + afterClose;

    /// <summary>
    /// The trading days among the last <paramref name="catchUpDays"/> whose
    /// session ended at least <paramref name="afterClose"/> ago and that are not
    /// <paramref name="done"/>, newest first. None from 45 minutes before a
    /// session opens until <paramref name="afterClose"/> after it closes.
    /// </summary>
    /// <param name="session">The NSE F&amp;O session of an IST day (the derivatives close, 15:45 from 7 Dec 2026).</param>
    public static DhanBarPlan Plan(
        DateTime nowUtc,
        Func<DateOnly, DhanSessionDay> session,
        TimeSpan afterClose,
        int catchUpDays,
        IReadOnlySet<DateOnly> done)
    {
        var today = IstTime.DateOf(nowUtc);
        var todays = session(today);
        if (todays.IsTradingDay && nowUtc >= todays.OpenUtc - QuietBeforeOpen && nowUtc < DueUtc(todays, afterClose))
            return DhanBarPlan.None;

        // The next session's quiet time: today's when it is still ahead, else the next trading day's.
        var until = DateTime.MaxValue;
        for (var d = today; d <= today.AddDays(14); d = d.AddDays(1))
        {
            var s = session(d);
            if (s.IsTradingDay && s.OpenUtc - QuietBeforeOpen > nowUtc)
            {
                until = s.OpenUtc - QuietBeforeOpen;
                break;
            }
        }

        var days = new List<DateOnly>();
        int trading = 0;
        for (var d = today; trading < Math.Max(1, catchUpDays) && d > today.AddDays(-31); d = d.AddDays(-1))
        {
            var s = session(d);
            if (!s.IsTradingDay || nowUtc < DueUtc(s, afterClose)) continue;
            trading++;
            if (!done.Contains(d)) days.Add(d);
        }

        return new DhanBarPlan(days, until);
    }
}

/// <summary>The pull's memory, for the worker and the status endpoint (a singleton).</summary>
public sealed class DhanStockBarState
{
    private readonly object _lock = new();
    private readonly HashSet<DateOnly> _done = new();

    /// <summary>The day being pulled now, with its progress; null when none is.</summary>
    public DhanBarPullReport? Running { get; private set; }

    /// <summary>The last pull that ended, finished or not.</summary>
    public DhanBarPullReport? Last { get; private set; }

    /// <summary>After a pull that stopped short or could not run, none starts again before this.</summary>
    public DateTime? RetryAfterUtc { get; private set; }

    public IReadOnlySet<DateOnly> Done
    {
        get
        {
            lock (_lock) return _done.ToHashSet();
        }
    }

    public void Progress(DhanBarPullReport report) => Running = report;

    public void Ended(DhanBarPullReport report, DateTime nowUtc, TimeSpan retryAfter)
    {
        lock (_lock)
        {
            Running = null;
            Last = report;
            if (report.Finished) _done.Add(report.Day);
            RetryAfterUtc = report.Finished ? null : nowUtc + retryAfter;
        }
    }

    /// <summary>
    /// A pull that threw before it could report: it waits like one that stopped
    /// short, so a failing query is not run again every minute.
    /// </summary>
    public void Failed(DateTime nowUtc, TimeSpan retryAfter)
    {
        lock (_lock)
        {
            Running = null;
            RetryAfterUtc = nowUtc + retryAfter;
        }
    }
}

/// <summary>
/// Pulls one day's bars: the contracts recorded that day, less those already
/// stored and those already answered with no bars, one intraday call each,
/// inserted in batches. Scoped.
/// </summary>
public sealed class DhanStockOptionBarPuller
{
    /// <summary>Rows gathered before they are written: about fifty contracts' days.</summary>
    private const int InsertBatch = 20_000;

    /// <summary>Empty answers gathered before they are written, so a restart mid-pull loses few.</summary>
    private const int EmptyBatch = 200;

    /// <summary>
    /// Rows per INSERT statement: above what one flush gathers (a batch plus one
    /// contract's day), so a flush is one statement and a contract's day is never
    /// half stored. A half-stored day would read as pulled and never be completed.
    /// </summary>
    private const int MaxRowsPerStatement = 50_000;

    /// <summary>A progress line every this many contracts.</summary>
    private const int ProgressEvery = 1_000;

    /// <summary>The share of the day's Dhan quota the pull may bring this process's count to.</summary>
    private const double QuotaShare = 0.9;

    private readonly DhanApiClient _api;
    private readonly TradingDbContext _db;
    private readonly DhanRateGate _gate;
    private readonly DhanStockBarState _state;
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly ILogger<DhanStockOptionBarPuller> _logger;
    private readonly TimeProvider _time;

    public DhanStockOptionBarPuller(
        DhanApiClient api,
        TradingDbContext db,
        DhanRateGate gate,
        DhanStockBarState state,
        IOptionsMonitor<DhanSettings> settings,
        ILogger<DhanStockOptionBarPuller> logger,
        TimeProvider? time = null)
    {
        _api = api;
        _db = db;
        _gate = gate;
        _state = state;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Waits before each retry of a refused or failed call; the importer's, shared.</summary>
    internal TimeSpan[] Backoff { get; init; } = DhanOptionHistoryImporter.Backoff;

    /// <summary>
    /// Every stock-option contract whose chain was stored on <paramref name="day"/>
    /// (IST), with its Dhan id; and how many had none.
    /// </summary>
    public async Task<(IReadOnlyList<DhanOptionContract> Contracts, int WithoutId)> ContractsAsync(DateOnly day, CancellationToken cancellationToken)
    {
        var stocks = (await DhanFnoStocks.NamesAsync(_db, day, cancellationToken)).ToList();
        var from = IstTime.StartOfDayUtc(day);
        var to = IstTime.StartOfDayUtc(day.AddDays(1));

        var recorded = await _db.OptionChainSnapshots.AsNoTracking()
            .Where(s => s.SourceKey == DhanProvider.Key && s.CapturedUtc >= from && s.CapturedUtc < to && stocks.Contains(s.Underlying))
            .Select(s => new { s.Symbol, s.Underlying, s.ExpiryDate, s.StrikePrice, s.OptionType })
            .Distinct()
            .ToListAsync(cancellationToken);

        var symbols = recorded.Select(r => r.Symbol).Distinct(StringComparer.Ordinal).ToList();
        var ids = new Dictionary<string, DhanInstrument>(StringComparer.Ordinal);
        foreach (var chunk in symbols.Chunk(2_000))
        {
            var batch = chunk.ToList();
            foreach (var v in await _db.InstrumentVendorSymbols.AsNoTracking()
                         .Where(v => v.ProviderKey == DhanProvider.Key && batch.Contains(v.CanonicalSymbol))
                         .Select(v => new { v.CanonicalSymbol, v.VendorSymbol })
                         .ToListAsync(cancellationToken))
            {
                if (DhanInstrument.Parse(v.VendorSymbol) is { } dhan && dhan.HasOpenInterest) ids.TryAdd(v.CanonicalSymbol, dhan);
            }
        }

        var contracts = recorded
            .GroupBy(r => r.Symbol, StringComparer.Ordinal)
            .Select(g => g.First())
            .Where(r => ids.ContainsKey(r.Symbol))
            .Select(r => new DhanOptionContract(r.Symbol, r.Underlying, r.ExpiryDate, r.StrikePrice, r.OptionType, ids[r.Symbol]))
            .OrderBy(c => c.Underlying, StringComparer.Ordinal).ThenBy(c => c.Expiry).ThenBy(c => c.Strike).ThenBy(c => c.OptionType, StringComparer.Ordinal)
            .ToList();
        return (contracts, symbols.Count - contracts.Count);
    }

    /// <summary>
    /// Pulls <paramref name="day"/>'s bars for the contracts that have none yet
    /// and have not answered with none since <paramref name="dueUtc"/>, stopping
    /// at <paramref name="untilUtc"/>, at a refusal no retry can fix, or when this
    /// process's Dhan requests reach 90% of the day's quota.
    /// </summary>
    /// <param name="dueUtc">When the day's bars were due (<see cref="DhanStockBarSchedule.DueUtc"/>): an empty answer from before it is asked again.</param>
    public async Task<DhanBarPullReport> PullAsync(DateOnly day, DateTime dueUtc, DateTime untilUtc, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var startedUtc = _time.GetUtcNow().UtcDateTime;
        var (contracts, withoutId) = await ContractsAsync(day, cancellationToken);

        var stored = (await OptionContractBarWriter.StoredSymbolsAsync(_db, day, DhanContractBars.Resolution, cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var knownEmpty = (await DhanEmptyAnswerLog.FinalAsync(_db, DhanEmptyAnswerLog.StockOptionBars, [day], _ => dueUtc, cancellationToken))
            .Select(e => e.Key)
            .ToHashSet(StringComparer.Ordinal);
        var todo = contracts.Where(c => !stored.Contains(c.Symbol) && !knownEmpty.Contains(c.Symbol)).ToList();
        int alreadyStored = contracts.Count(c => stored.Contains(c.Symbol));
        int wasEmpty = contracts.Count - alreadyStored - todo.Count;

        int pulled = 0, empty = 0, failed = 0, retries = 0;
        long rows = 0;
        string? stopped = null;
        string? lastFailure = null;
        var pending = new List<OptionContractBar>(InsertBatch + 1_000);
        var answeredEmpty = new List<(string Key, DateOnly Day)>(EmptyBatch);
        long quota = (long)(Math.Max(1, _settings.CurrentValue.DataRequestsPerDay) * QuotaShare);

        if (todo.Count > 0)
        {
            _logger.LogInformation(
                "Dhan stock option bars for {Day:dd MMM}: {Todo} contract(s) to pull of {Contracts} recorded that day ({Stored} already stored, {KnownEmpty} answered with no bars before, {WithoutId} without a Dhan id).",
                day, todo.Count, contracts.Count, alreadyStored, wasEmpty, withoutId);
        }

        DhanBarPullReport Report() => new(day, contracts.Count, withoutId, alreadyStored, wasEmpty, pulled, empty, failed, rows, retries, stopped, clock.Elapsed);

        // The rows, then the empty answers. These carry the pull's start, no later
        // than any of them was asked, so none reads as more final than it is.
        async Task FlushAsync(CancellationToken token)
        {
            rows += await InsertAsync(pending, token);
            pending.Clear();
            await DhanEmptyAnswerLog.AddAsync(_db, DhanEmptyAnswerLog.StockOptionBars, answeredEmpty, startedUtc, token);
            answeredEmpty.Clear();
        }

        foreach (var contract in todo)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_time.GetUtcNow().UtcDateTime >= untilUtc)
            {
                stopped = "the next session is about to open; the rest is pulled after its close";
                break;
            }
            if (_gate.Today().Total >= quota)
            {
                stopped = $"this process's Dhan requests today reached {quota:N0}, 90% of the day's quota";
                break;
            }

            try
            {
                var bars = await FetchAsync(contract, day, () => retries++, cancellationToken);
                pulled++;
                if (bars.Count == 0)
                {
                    empty++;
                    answeredEmpty.Add((contract.Symbol, day));
                }
                pending.AddRange(bars);
            }
            catch (DhanApiException ex) when (ex.StopsEverything)
            {
                stopped = ex.Message;
                break;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                failed++;
                if (lastFailure != ex.Message)
                    _logger.LogWarning("Dhan stock option bars {Symbol} {Day:dd MMM}: {Message}", contract.Symbol, day, ex.Message);
                lastFailure = ex.Message;
            }

            if (pending.Count >= InsertBatch || answeredEmpty.Count >= EmptyBatch)
                await FlushAsync(cancellationToken);

            if ((pulled + failed) % ProgressEvery == 0)
            {
                var progress = Report();
                _state.Progress(progress);
                _logger.LogInformation("Dhan stock option bars for {Day:dd MMM}: {Done} of {Todo} contracts in {Minutes:0} min; Dhan requests today {Requests:N0}.",
                    day, pulled + failed, todo.Count, clock.Elapsed.TotalMinutes, _gate.Today().Total);
            }
            else
            {
                _state.Progress(Report());
            }
        }

        await FlushAsync(CancellationToken.None);
        return Report();
    }

    /// <summary>One contract's day, retried with the importer's backoff on throttling, Dhan's own errors and the network.</summary>
    private async Task<List<OptionContractBar>> FetchAsync(DhanOptionContract contract, DateOnly day, Action onRetry, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var document = await _api.PostAsync("/charts/intraday", DhanContractBars.Request(contract.Dhan, day), DhanRateClass.Data, cancellationToken);
                return DhanContractBars.Parse(document.RootElement, contract, day);
            }
            catch (Exception ex) when (attempt < Backoff.Length && DhanOptionHistoryImporter.IsTransient(ex, cancellationToken))
            {
                onRetry();
                await Task.Delay(Backoff[attempt], _time, cancellationToken);
            }
        }
    }

    /// <summary>Inserts rows, skipping any already stored (same contract, resolution and bar). Returns the rows inserted.</summary>
    public Task<int> InsertAsync(IReadOnlyList<OptionContractBar> rows, CancellationToken cancellationToken) =>
        OptionContractBarWriter.InsertAsync(_db, rows, MaxRowsPerStatement, cancellationToken);
}

/// <summary>Writes option_contract_bars, for the evening's bar pull and the five-year backfill.</summary>
public static class OptionContractBarWriter
{
    /// <summary>
    /// The contracts that already have <paramref name="resolution"/> bars on the IST
    /// <paramref name="day"/>. On PostgreSQL the symbol is read as text: TimescaleDB
    /// 2.28 cannot plan a DISTINCT on a varchar column the columnstore orders by
    /// when the range covers part of a compressed chunk ("missing operator
    /// 1(1043,1043) in opfamily 1994"). An IST day always covers part of two
    /// UTC-day chunks, so every day older than the compression policy hit it.
    /// </summary>
    public static async Task<List<string>> StoredSymbolsAsync(TradingDbContext db, DateOnly day, string resolution, CancellationToken cancellationToken)
    {
        var from = IstTime.StartOfDayUtc(day);
        var to = IstTime.StartOfDayUtc(day.AddDays(1));

        if (!db.Database.IsNpgsql())
        {
            // The in-memory provider the unit tests use.
            return await db.OptionContractBars.AsNoTracking()
                .Where(b => b.BarStartUtc >= from && b.BarStartUtc < to && b.Resolution == resolution)
                .Select(b => b.Symbol)
                .Distinct()
                .ToListAsync(cancellationToken);
        }

        return await db.Database.SqlQuery<string>($"""
            SELECT DISTINCT "Symbol"::text AS "Value"
            FROM option_contract_bars
            WHERE "BarStartUtc" >= {from} AND "BarStartUtc" < {to} AND "Resolution" = {resolution}
            """).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Inserts rows, skipping any already stored (same contract, resolution and bar),
    /// at most <paramref name="maxRowsPerStatement"/> to a statement. Returns the rows inserted.
    /// </summary>
    public static async Task<int> InsertAsync(TradingDbContext db, IReadOnlyList<OptionContractBar> rows, int maxRowsPerStatement, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return 0;

        if (!db.Database.IsNpgsql())
        {
            // The in-memory provider the unit tests use: the same rule, without SQL.
            var symbols = rows.Select(r => r.Symbol).Distinct().ToList();
            var existing = (await db.OptionContractBars.AsNoTracking()
                    .Where(b => symbols.Contains(b.Symbol))
                    .Select(b => new { b.Symbol, b.Resolution, b.BarStartUtc })
                    .ToListAsync(cancellationToken))
                .Select(b => (b.Symbol, b.Resolution, b.BarStartUtc))
                .ToHashSet();
            var fresh = rows.Where(r => existing.Add((r.Symbol, r.Resolution, r.BarStartUtc))).ToList();
            db.OptionContractBars.AddRange(fresh);
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return fresh.Count;
        }

        int inserted = 0;
        foreach (var batch in rows.Chunk(Math.Max(1, maxRowsPerStatement)))
        {
            inserted += await db.Database.ExecuteIntoCompressedAsync(
                """
                INSERT INTO option_contract_bars
                    ("Symbol", "Underlying", "ExpiryDate", "Strike", "OptionType", "Resolution", "BarStartUtc",
                     "Open", "High", "Low", "Close", "Volume", "OpenInterest", "SourceKey")
                SELECT * FROM unnest(
                    @symbol, @underlying, @expiry, @strike, @type, @resolution, @start,
                    @open, @high, @low, @close, @volume, @oi, @source)
                ON CONFLICT DO NOTHING
                """,
                new object[]
                {
                    Array("symbol", NpgsqlDbType.Text, batch.Select(r => r.Symbol).ToArray()),
                    Array("underlying", NpgsqlDbType.Text, batch.Select(r => r.Underlying).ToArray()),
                    Array("expiry", NpgsqlDbType.Date, batch.Select(r => r.ExpiryDate).ToArray()),
                    Array("strike", NpgsqlDbType.Numeric, batch.Select(r => r.Strike).ToArray()),
                    Array("type", NpgsqlDbType.Text, batch.Select(r => r.OptionType).ToArray()),
                    Array("resolution", NpgsqlDbType.Text, batch.Select(r => r.Resolution).ToArray()),
                    Array("start", NpgsqlDbType.TimestampTz, batch.Select(r => DateTime.SpecifyKind(r.BarStartUtc, DateTimeKind.Utc)).ToArray()),
                    Array("open", NpgsqlDbType.Numeric, batch.Select(r => r.Open).ToArray()),
                    Array("high", NpgsqlDbType.Numeric, batch.Select(r => r.High).ToArray()),
                    Array("low", NpgsqlDbType.Numeric, batch.Select(r => r.Low).ToArray()),
                    Array("close", NpgsqlDbType.Numeric, batch.Select(r => r.Close).ToArray()),
                    Array("volume", NpgsqlDbType.Bigint, batch.Select(r => r.Volume).ToArray()),
                    Array("oi", NpgsqlDbType.Bigint, batch.Select(r => r.OpenInterest).ToArray()),
                    Array("source", NpgsqlDbType.Text, batch.Select(r => r.SourceKey).ToArray()),
                },
                cancellationToken);
        }

        return inserted;
    }

    private static NpgsqlParameter Array<T>(string name, NpgsqlDbType type, T[] values) =>
        new(name, NpgsqlDbType.Array | type) { Value = values };
}

/// <summary>
/// The requests the evening's bar pull and the five-year backfill sent that Dhan
/// answered with no bars, in dhan_empty_answers. Bars mark a request done by being
/// stored; these mark the rest, so a restart does not ask them again.
/// </summary>
public static class DhanEmptyAnswerLog
{
    /// <summary>The evening's bar pull; the key is the contract's symbol.</summary>
    public const string StockOptionBars = "stock-option-bars";

    /// <summary>The five-year backfill; the key is <see cref="BackfillKey"/>.</summary>
    public const string StockBackfill = "stock-backfill";

    /// <summary>The backfill's key: a stock and its expiry code, "TCS:1".</summary>
    public static string BackfillKey(string stock, int expiryCode) =>
        string.Create(CultureInfo.InvariantCulture, $"{stock}:{expiryCode}");

    /// <summary>
    /// The (key, day) pairs <paramref name="job"/> found empty on <paramref name="days"/>,
    /// asked no earlier than <paramref name="dueUtc"/> of their day. An answer given
    /// before a day's bars were due is not final: it is left out, so it is asked again.
    /// </summary>
    public static async Task<HashSet<(string Key, DateOnly Day)>> FinalAsync(
        TradingDbContext db, string job, IReadOnlyCollection<DateOnly> days, Func<DateOnly, DateTime> dueUtc, CancellationToken cancellationToken)
    {
        var list = days.Distinct().ToList();
        var answers = await db.DhanEmptyAnswers.AsNoTracking()
            .Where(e => e.Job == job && list.Contains(e.Day))
            .Select(e => new { e.Key, e.Day, e.AskedUtc })
            .ToListAsync(cancellationToken);
        return answers.Where(a => a.AskedUtc >= dueUtc(a.Day)).Select(a => (a.Key, a.Day)).ToHashSet();
    }

    /// <summary>Keeps <paramref name="answers"/> as answered with no bars at <paramref name="askedUtc"/>; one kept before takes the new time.</summary>
    public static async Task AddAsync(
        TradingDbContext db, string job, IReadOnlyCollection<(string Key, DateOnly Day)> answers, DateTime askedUtc, CancellationToken cancellationToken)
    {
        if (answers.Count == 0) return;
        askedUtc = DateTime.SpecifyKind(askedUtc, DateTimeKind.Utc);
        var keys = answers.Select(a => a.Key).Distinct(StringComparer.Ordinal).ToList();
        var days = answers.Select(a => a.Day).Distinct().ToList();
        var known = (await db.DhanEmptyAnswers
                .Where(e => e.Job == job && days.Contains(e.Day) && keys.Contains(e.Key))
                .ToListAsync(cancellationToken))
            .ToDictionary(e => (e.Key, e.Day));

        foreach (var (key, day) in answers.Distinct())
        {
            if (known.TryGetValue((key, day), out var row))
                row.AskedUtc = askedUtc;
            else
                db.DhanEmptyAnswers.Add(new DhanEmptyAnswer { Job = job, Day = day, Key = key, AskedUtc = askedUtc });
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }
}

/// <summary>
/// Runs the bar pull after the close on trading days, and for any of the last
/// few trading days a pull did not finish, while
/// <see cref="DhanStockChainSettings.Enabled"/> and <see cref="DhanStockChainSettings.PullBars"/>
/// are on (read every check: no restart to turn it on).
/// </summary>
public sealed class DhanStockOptionBarWorker : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>After a pull that stopped short (a refusal, the quota), the next try waits this long.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);

    private readonly IServiceScopeFactory _scopes;
    private readonly IMarketSessionService _sessions;
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly DhanStockBarState _state;
    private readonly ILogger<DhanStockOptionBarWorker> _logger;

    public DhanStockOptionBarWorker(
        IServiceScopeFactory scopes,
        IMarketSessionService sessions,
        IOptionsMonitor<DhanSettings> settings,
        DhanStockBarState state,
        ILogger<DhanStockOptionBarWorker> logger)
    {
        _scopes = scopes;
        _sessions = sessions;
        _settings = settings;
        _state = state;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(CheckEvery, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A pull that could not run waits like one that stopped short; it never stops the loop.
                _state.Failed(DateTime.UtcNow, RetryAfter);
                _logger.LogWarning(ex, "Dhan stock option bars: the pull could not run; the next try is in {Minutes:0} min.", RetryAfter.TotalMinutes);
            }

            try { await Task.Delay(CheckEvery, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(DateTime nowUtc, CancellationToken stoppingToken)
    {
        var settings = _settings.CurrentValue.StockChains;
        if (!settings.Enabled || !settings.PullBars) return;
        if (_state.RetryAfterUtc is { } retry && nowUtc < retry) return;

        var afterClose = TimeSpan.FromMinutes(Math.Max(0, settings.BarsAfterCloseMinutes));
        var plan = DhanStockBarSchedule.Plan(nowUtc, Session, afterClose, settings.BarsCatchUpDays, _state.Done);

        foreach (var day in plan.Days)
        {
            await using var scope = _scopes.CreateAsyncScope();
            var due = DhanStockBarSchedule.DueUtc(Session(day), afterClose);
            var report = await scope.ServiceProvider.GetRequiredService<DhanStockOptionBarPuller>().PullAsync(day, due, plan.UntilUtc, stoppingToken);
            _state.Ended(report, DateTime.UtcNow, RetryAfter);

            if (report.Pulled + report.Failed > 0 || !report.Finished)
            {
                _logger.Log(report.Finished ? LogLevel.Information : LogLevel.Warning,
                    "Dhan stock option bars for {Day:dd MMM}: {Pulled} contract(s) pulled, {Rows:N0} rows, {Empty} empty, {Failed} failed, {Retries} retried, in {Minutes:0} min{Stopped}.",
                    day, report.Pulled, report.Rows, report.Empty, report.Failed, report.Retries, report.Took.TotalMinutes,
                    report.Finished ? string.Empty : $"; stopped: {report.StoppedBecause}");
            }

            if (!report.Finished) break;
        }
    }

    private DhanSessionDay Session(DateOnly day)
    {
        var info = _sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
        return new DhanSessionDay(info.IsTradingDay, info.SessionOpenUtc, info.SessionCloseUtc);
    }
}
