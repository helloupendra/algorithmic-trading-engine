using System.Globalization;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>A futures contract the depth recorder can subscribe, with its Dhan id.</summary>
/// <param name="Symbol">The platform's symbol ("NSE:NIFTY26DECFUT").</param>
/// <param name="Segment">Dhan's segment ("NSE_FNO").</param>
public sealed record DhanDepth200Contract(string Symbol, string Segment, long SecurityId, DateOnly Expiry);

/// <summary>One stretch of a day recorded on one contract: one recorder process, started at <see cref="FromUtc"/>, stopping itself at <see cref="UntilUtc"/>.</summary>
public sealed record DhanDepth200Leg(DhanDepth200Contract Contract, DateTime FromUtc, DateTime UntilUtc);

/// <summary>A trading day's recording: one leg, or two on the near month's expiry day once the derivatives close later than it.</summary>
public sealed record DhanDepth200Plan(DateOnly Session, IReadOnlyList<DhanDepth200Leg> Legs, IReadOnlyList<string> Warnings);

/// <summary>
/// When the 200-level depth is recorded, and on which contract. Pure, so the
/// window, the holiday skip, the expiry-day roll and the retry rule are pinned
/// by tests.
/// </summary>
/// <remarks>
/// <para>
/// The window is the day's derivatives session from the session service (FO):
/// 09:15 to 15:30, and to 15:45 from 7 Dec 2026, with a special session's own
/// hours. The socket opens two minutes before the open, so it is subscribed
/// before the first trade, and closes two minutes after the close, after the
/// last book.
/// </para>
/// <para>
/// The contract is the nearest NSE future of the underlying. On its expiry day
/// it trades only to the cash close (SEBI circular of 15 Oct 2026, para 4.2.4),
/// so from 7 Dec 2026, when the derivatives trade on to 15:45, the day has two
/// legs: the expiring contract to a minute past its close (its last book), then
/// the next month to the end. Before 7 Dec both close at 15:30 and the expiring
/// contract is recorded to the end; the next month takes over the day after.
/// </para>
/// </remarks>
public static class DhanDepth200Schedule
{
    /// <summary>The socket opens this long before the open.</summary>
    public static readonly TimeSpan ConnectBeforeOpen = TimeSpan.FromMinutes(2);

    /// <summary>And is closed this long after the close.</summary>
    public static readonly TimeSpan DisconnectAfterClose = TimeSpan.FromMinutes(2);

    /// <summary>On expiry day the expiring contract is kept this long past its close, for its last book.</summary>
    public static readonly TimeSpan ExpiringContractGrace = TimeSpan.FromMinutes(1);

    /// <summary>A start later than this before a leg's end is not worth a socket.</summary>
    public static readonly TimeSpan LastStartBeforeEnd = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Processes allowed per leg: the first, and five more after one that failed
    /// (a crash, the API's session briefly unreadable, its connects used up). With
    /// at most ten connects in each, at least 5 s apart and backing off to two
    /// minutes, a day can make no more than sixty: a reconnect loop is how the
    /// client id got blocked on 16 Sep 2026.
    /// </summary>
    public const int MaxStartsPerLeg = 6;

    /// <summary>The pause before a leg's second start; it doubles for each start after, to <see cref="MaxRetryAfter"/>.</summary>
    public static readonly TimeSpan FirstRetryAfter = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(16);

    /// <summary>
    /// The day's plan, or null on a day the derivatives do not trade.
    /// </summary>
    /// <param name="openUtc">The derivatives' open, from the session service (FO).</param>
    /// <param name="closeUtc">The derivatives' close (FO).</param>
    /// <param name="expiringCloseUtc">When an index contract expiring that day stops: the cash close (CM).</param>
    /// <param name="futures">The underlying's futures with Dhan ids, any order.</param>
    public static DhanDepth200Plan? PlanOn(
        DateOnly day, bool isTradingDay, DateTime openUtc, DateTime closeUtc, DateTime expiringCloseUtc,
        IReadOnlyList<DhanDepth200Contract> futures)
    {
        if (!isTradingDay) return null;

        var start = openUtc - ConnectBeforeOpen;
        var end = closeUtc + DisconnectAfterClose;
        var ahead = futures.Where(f => f.Expiry >= day).OrderBy(f => f.Expiry).ThenBy(f => f.Symbol, StringComparer.Ordinal).ToList();
        if (ahead.Count == 0)
        {
            return new DhanDepth200Plan(day, [],
                ["No future of the underlying with a Dhan id expires today or later: has the morning's instrument import run?"]);
        }

        var near = ahead[0];
        if (near.Expiry != day || expiringCloseUtc >= closeUtc)
            return new DhanDepth200Plan(day, [new DhanDepth200Leg(near, start, end)], []);

        var roll = expiringCloseUtc + ExpiringContractGrace;
        var next = ahead.FirstOrDefault(f => f.Expiry > day);
        if (next is null)
        {
            return new DhanDepth200Plan(day, [new DhanDepth200Leg(near, start, roll)],
                [$"{near.Symbol} expires today and no later future has a Dhan id, so nothing is recorded after {IstTime.ToIst(roll):HH:mm} IST."]);
        }

        return new DhanDepth200Plan(day, [new DhanDepth200Leg(near, start, roll), new DhanDepth200Leg(next, roll, end)], []);
    }

    /// <summary>The leg that is on at <paramref name="nowUtc"/>, if any.</summary>
    public static DhanDepth200Leg? LegAt(DateTime nowUtc, DhanDepth200Plan? plan)
        => plan?.Legs.FirstOrDefault(l => nowUtc >= l.FromUtc && nowUtc < l.UntilUtc);

    /// <summary>The least time between a leg's start number <paramref name="starts"/> and the next.</summary>
    public static TimeSpan RetryAfter(int starts)
    {
        if (starts <= 0) return TimeSpan.Zero;
        var pause = FirstRetryAfter * Math.Pow(2, Math.Min(starts - 1, 10));
        return pause < MaxRetryAfter ? pause : MaxRetryAfter;
    }

    /// <summary>Whether to start a recorder for <paramref name="leg"/> now.</summary>
    public static bool Due(DateTime nowUtc, DhanDepth200Leg? leg, DhanDepth200LegRecord record, bool stoppedToday)
    {
        if (leg is null || stoppedToday) return false;
        if (record.Running || record.Done || record.Starts >= MaxStartsPerLeg) return false;
        if (record.LastStartUtc is { } last && nowUtc - last < RetryAfter(record.Starts)) return false;
        return nowUtc >= leg.FromUtc && nowUtc < leg.UntilUtc - LastStartBeforeEnd;
    }

    /// <summary>
    /// What a process's exit code means. The contract with
    /// <c>market_data/live/dhan_depth.py</c>: change both together.
    /// </summary>
    public static DhanDepth200Exit ReadExit(int? exitCode) => exitCode switch
    {
        0 => DhanDepth200Exit.Recorded,
        3 => DhanDepth200Exit.NothingStreamed,
        4 => DhanDepth200Exit.Refused,
        5 => DhanDepth200Exit.Busy,
        _ => DhanDepth200Exit.Failed,
    };
}

/// <summary>How one recorder process ended.</summary>
public enum DhanDepth200Exit
{
    /// <summary>Exit 0: it stayed to the end of its leg and stored depth rows.</summary>
    Recorded,

    /// <summary>Exit 3: it stayed to the end and Dhan sent no depth packet.</summary>
    NothingStreamed,

    /// <summary>Exit 4: Dhan refused it (805 too many sockets, 806 no data plan, a token refused with no other to try). Nothing more today.</summary>
    Refused,

    /// <summary>Exit 5: another depth recorder held the lock (one left running by an API that died). Tried again later, like a failure.</summary>
    Busy,

    /// <summary>Anything else: it may be started again while the leg and its starts allow.</summary>
    Failed,
}

/// <summary>What one leg's recorder has done today, as far as this API process knows.</summary>
/// <param name="Done">True once a process stayed to the leg's end.</param>
public sealed record DhanDepth200LegRecord(int Starts, DateTime? LastStartUtc, bool Running, bool Done)
{
    public static readonly DhanDepth200LegRecord None = new(0, null, false, false);
}

/// <summary>
/// The recorder's day, shared by the scheduler that starts it and the status
/// endpoint that reports it. A singleton; an API restart starts the day afresh,
/// which allows each leg <see cref="DhanDepth200Schedule.MaxStartsPerLeg"/> more starts.
/// Not sealed: the trades recorder keeps its own day the same way, in a singleton
/// of its own (<see cref="DhanTradesState"/>).
/// </summary>
public class DhanDepth200State
{
    private readonly object _gate = new();
    private DateOnly? _session;
    private readonly Dictionary<long, DhanDepth200LegRecord> _legs = [];
    private string? _stoppedBecause;
    private readonly HashSet<string> _said = [];

    /// <summary>The last process's outcome, in a line; null before the first.</summary>
    public string? LastOutcome { get; private set; }

    public DateTime? LastEndedUtc { get; private set; }

    /// <summary>The leg's record today, by its contract's security id.</summary>
    public DhanDepth200LegRecord Leg(DateOnly session, long securityId)
    {
        lock (_gate)
        {
            Roll(session);
            return _legs.GetValueOrDefault(securityId, DhanDepth200LegRecord.None);
        }
    }

    /// <summary>Why nothing more is started today; null while it may be.</summary>
    public string? StoppedBecause(DateOnly session)
    {
        lock (_gate)
        {
            Roll(session);
            return _stoppedBecause;
        }
    }

    public void Started(DateOnly session, long securityId, DateTime atUtc)
    {
        lock (_gate)
        {
            Roll(session);
            var leg = _legs.GetValueOrDefault(securityId, DhanDepth200LegRecord.None);
            _legs[securityId] = leg with { Starts = leg.Starts + 1, LastStartUtc = atUtc, Running = true };
        }
    }

    public void Ended(DateOnly session, long securityId, DateTime atUtc, DhanDepth200Exit exit, string outcome)
    {
        lock (_gate)
        {
            Roll(session);
            var leg = _legs.GetValueOrDefault(securityId, DhanDepth200LegRecord.None);
            bool ranToTheEnd = exit is DhanDepth200Exit.Recorded or DhanDepth200Exit.NothingStreamed;
            _legs[securityId] = leg with { Running = false, Done = leg.Done || ranToTheEnd };
            if (exit == DhanDepth200Exit.Refused) _stoppedBecause ??= outcome;
            LastOutcome = outcome;
            LastEndedUtc = atUtc;
        }
    }

    /// <summary>True the first time <paramref name="what"/> is asked about on a day: for the one System message a day.</summary>
    public bool FirstTime(DateOnly session, string what)
    {
        lock (_gate)
        {
            Roll(session);
            return _said.Add(what);
        }
    }

    private void Roll(DateOnly session)
    {
        if (_session == session) return;
        _session = session;
        _legs.Clear();
        _said.Clear();
        _stoppedBecause = null;
    }
}

/// <summary>The futures the recorder can subscribe: the underlying's NSE futures not yet expired, with the Dhan ids from the morning's import.</summary>
public sealed class DhanDepth200Contracts
{
    private readonly TradingDbContext _db;

    public DhanDepth200Contracts(TradingDbContext db) => _db = db;

    /// <summary>Nearest expiry first, one contract per expiry, at most three.</summary>
    public async Task<IReadOnlyList<DhanDepth200Contract>> FuturesAsync(string underlying, DateOnly today, CancellationToken cancellationToken = default)
    {
        var name = (underlying ?? string.Empty).Trim().ToUpperInvariant();
        var rows = await _db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && i.InstrumentType == "FUT" && i.Underlying == name && i.ExpiryDate != null && i.ExpiryDate >= today)
            .Join(_db.InstrumentVendorSymbols.AsNoTracking().Where(v => v.ProviderKey == DhanProvider.Key),
                i => i.Symbol, v => v.CanonicalSymbol,
                (i, v) => new { i.Symbol, Expiry = i.ExpiryDate!.Value, v.VendorSymbol })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => (r.Symbol, r.Expiry, Dhan: DhanInstrument.Parse(r.VendorSymbol)))
            .Where(r => r.Dhan is { Segment: DhanInstruments.NseFno })
            .Select(r => new DhanDepth200Contract(r.Symbol, r.Dhan!.Segment, r.Dhan.SecurityId, r.Expiry))
            .OrderBy(c => c.Expiry).ThenBy(c => c.Symbol, StringComparer.Ordinal)
            .DistinctBy(c => c.Expiry)
            .Take(3)
            .ToList();
    }
}

/// <summary>The recorder's command line: the contract with <c>market_data/live/dhan_depth.py</c>.</summary>
public static class DhanDepth200Command
{
    public const string Module = "market_data.live.dhan_depth";

    public static IReadOnlyList<string> Arguments(DateOnly session, DhanDepth200Leg leg, DhanDepth200Settings settings) =>
    [
        "-m", Module,
        "--session", session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "--segment", leg.Contract.Segment,
        "--security-id", leg.Contract.SecurityId.ToString(CultureInfo.InvariantCulture),
        "--symbol", leg.Contract.Symbol,
        "--until", leg.UntilUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        "--snapshot-every", Math.Max(1, settings.SnapshotEverySeconds).ToString(CultureInfo.InvariantCulture),
        "--min-interval-ms", Math.Max(0, settings.MinIntervalMs).ToString(CultureInfo.InvariantCulture),
    ];
}

/// <summary>One row as the recorder posts it (<c>POST /api/Dhan/depth200/rows</c>). Prices in paise.</summary>
public sealed record DhanDepth200RowIn(
    DateTime ReceivedUtc,
    string Kind,
    long Seq,
    int Connection,
    string? Side = null,
    int[]? Prices = null,
    int[]? Quantities = null,
    int[]? Orders = null,
    int? BestPrice = null,
    int? BestQuantity = null,
    int? EdgePrice = null,
    int Levels = 0,
    long TotalQuantity = 0,
    long TotalOrders = 0,
    string? Raw = null,
    int? Code = null,
    int? Reason = null,
    string? Note = null);

/// <summary>A post of rows, all of one instrument.</summary>
public sealed record DhanDepth200Batch(DateOnly Session, string? Symbol, string? Segment, long SecurityId, IReadOnlyList<DhanDepth200RowIn>? Rows);

/// <summary>A batch refused as a whole, with why.</summary>
public sealed class DhanDepth200BatchException(string message) : ArgumentException(message);

/// <summary>A day's stored rows by kind and side, and when the first and last arrived.</summary>
public sealed record DhanDepth200DayCounts(IReadOnlyDictionary<string, int> Rows, DateTime? FirstUtc, DateTime? LastUtc, string? Symbol);

/// <summary>One chunk (one UTC day) of the table on disk, from TimescaleDB.</summary>
public sealed record DhanDepth200ChunkSize(DateTime DayStartUtc, bool Compressed, long? TotalBytes, long? BeforeCompressionBytes, long? AfterCompressionBytes);

/// <summary>The book at the start of a range, both sides, and the rows inside it.</summary>
public sealed record DhanDepth200Range(
    long SecurityId,
    string? Symbol,
    DateTime FromUtc,
    DateTime ToUtc,
    DhanDepth200Book? Bid,
    DhanDepth200Book? Ask,
    IReadOnlyList<DhanDepth200Update> Updates,
    bool Truncated);

/// <summary>Writes the recorder's rows, and reads them back for a time range.</summary>
public sealed class DhanDepth200Store
{
    /// <summary>The most rows one post may carry. The recorder sends about two seconds' worth at a time.</summary>
    public const int MaxBatch = 5000;

    /// <summary>Dhan's book is 200 levels a side.</summary>
    public const int MaxBookLevels = 200;

    /// <summary>A change can at most take out every level and put in as many new ones.</summary>
    public const int MaxChangeLevels = 2 * MaxBookLevels;

    /// <summary>The longest packet kept: Dhan's are 3,212 bytes; a frame the parser could not split is kept whole, up to this.</summary>
    public const int MaxRawBytes = 16 * 1024;

    /// <summary>How far before a range's start a snapshot is looked for. The recorder writes one a side at least every minute.</summary>
    public static readonly TimeSpan SnapshotLookback = TimeSpan.FromMinutes(30);

    private static readonly HashSet<string> Segments = new(StringComparer.Ordinal) { DhanInstruments.NseEquity, DhanInstruments.NseFno };

    private readonly TradingDbContext _db;

    public DhanDepth200Store(TradingDbContext db) => _db = db;

    /// <summary>
    /// Validates the whole batch first, then stores what is not stored yet in one
    /// save; returns the rows written. A batch posted twice (an answer lost after
    /// the save) stores nothing the second time.
    /// </summary>
    /// <exception cref="DhanDepth200BatchException">The batch is refused as a whole; nothing was stored.</exception>
    public async Task<int> StoreAsync(DhanDepth200Batch batch, CancellationToken cancellationToken = default)
    {
        var rows = ToRows(batch);
        if (rows.Count == 0) return 0;

        var from = rows.Min(r => r.ReceivedUtc);
        var to = rows.Max(r => r.ReceivedUtc);
        var stored = (await _db.DhanDepth200Updates.AsNoTracking()
                .Where(u => u.SecurityId == batch.SecurityId && u.ReceivedUtc >= from && u.ReceivedUtc <= to)
                .Select(u => new { u.ReceivedUtc, u.Side, u.Seq })
                .ToListAsync(cancellationToken))
            .Select(k => (k.ReceivedUtc, k.Side, k.Seq))
            .ToHashSet();
        var fresh = rows.Where(r => !stored.Contains((r.ReceivedUtc, r.Side, r.Seq))).ToList();
        if (fresh.Count == 0) return 0;

        _db.DhanDepth200Updates.AddRange(fresh);
        await _db.SaveChangesAsync(cancellationToken);
        _db.ChangeTracker.Clear();
        return fresh.Count;
    }

    /// <summary>The rows a batch becomes. Public for tests.</summary>
    public static List<DhanDepth200Update> ToRows(DhanDepth200Batch batch)
    {
        var items = batch.Rows ?? [];
        if (items.Count > MaxBatch) throw new DhanDepth200BatchException($"At most {MaxBatch} rows per post; this one has {items.Count}.");
        if (batch.SecurityId <= 0) throw new DhanDepth200BatchException("The batch names no security id.");
        if (batch.Segment is null || !Segments.Contains(batch.Segment))
            throw new DhanDepth200BatchException($"Segment \"{batch.Segment}\" is not one Dhan serves 200-level depth for ({string.Join(", ", Segments)}).");
        if (string.IsNullOrWhiteSpace(batch.Symbol) || batch.Symbol.Length > 64)
            throw new DhanDepth200BatchException("The batch's symbol is missing or longer than 64 characters.");

        var rows = new List<DhanDepth200Update>(items.Count);
        var keys = new HashSet<(DateTime, string, long)>();
        for (int i = 0; i < items.Count; i++)
        {
            var r = items[i];
            string Where(string what) => $"Row {i}: {what}";

            if (!DhanDepth200Kinds.All.Contains(r.Kind))
                throw new DhanDepth200BatchException(Where($"kind \"{r.Kind}\" is not one of {string.Join(", ", DhanDepth200Kinds.All)}."));
            bool book = r.Kind is DhanDepth200Kinds.Snapshot or DhanDepth200Kinds.Change;
            string side = r.Side ?? string.Empty;
            if (book ? !DhanDepth200Sides.All.Contains(side) : side.Length != 0)
                throw new DhanDepth200BatchException(Where(book ? "a snapshot or change needs side bid or ask." : "only a snapshot or change has a side."));
            if (r.Seq < 1 || r.Connection is < 1 or > short.MaxValue)
                throw new DhanDepth200BatchException(Where("seq and connection count from 1."));

            int[] prices = r.Prices ?? [], quantities = r.Quantities ?? [], orders = r.Orders ?? [];
            if (prices.Length != quantities.Length || prices.Length != orders.Length)
                throw new DhanDepth200BatchException(Where("prices, quantities and orders must be as long as each other."));
            int most = r.Kind == DhanDepth200Kinds.Change ? MaxChangeLevels : r.Kind == DhanDepth200Kinds.Snapshot ? MaxBookLevels : 0;
            if (prices.Length > most)
                throw new DhanDepth200BatchException(Where($"a {r.Kind} holds at most {most} levels; this one has {prices.Length}."));
            if (prices.Any(p => p <= 0) || orders.Any(o => o < 0) || quantities.Any(q => q < 0)
                || (r.Kind == DhanDepth200Kinds.Snapshot && quantities.Any(q => q == 0)))
                throw new DhanDepth200BatchException(Where("prices must be positive and quantities and orders not negative (a snapshot has no empty level)."));
            if (prices.Distinct().Count() != prices.Length)
                throw new DhanDepth200BatchException(Where("a price appears twice."));
            if (r.Levels is < 0 or > MaxBookLevels || r.TotalQuantity < 0 || r.TotalOrders < 0)
                throw new DhanDepth200BatchException(Where("the summary is out of range."));

            byte[]? raw = null;
            if (r.Raw is not null)
            {
                try
                {
                    raw = Convert.FromBase64String(r.Raw);
                }
                catch (FormatException)
                {
                    throw new DhanDepth200BatchException(Where("raw is not base64."));
                }
                if (raw.Length == 0 || raw.Length > MaxRawBytes)
                    throw new DhanDepth200BatchException(Where($"raw holds {raw.Length} bytes; 1 to {MaxRawBytes} are kept."));
            }
            else if (!book)
            {
                throw new DhanDepth200BatchException(Where($"a {r.Kind} row is kept for its bytes, and has none."));
            }

            var received = DateTime.SpecifyKind(r.ReceivedUtc.ToUniversalTime(), DateTimeKind.Utc);
            if (!keys.Add((received, side, r.Seq)))
                throw new DhanDepth200BatchException(Where("the same side, time and seq as an earlier row."));

            rows.Add(new DhanDepth200Update
            {
                ReceivedUtc = received,
                SessionDate = batch.Session,
                SecurityId = batch.SecurityId,
                ExchangeSegment = batch.Segment,
                Symbol = batch.Symbol.Trim(),
                Side = side,
                Kind = r.Kind,
                Seq = r.Seq,
                Connection = (short)r.Connection,
                PricesPaise = prices,
                Quantities = quantities,
                Orders = orders,
                BestPricePaise = r.BestPrice,
                BestQuantity = r.BestQuantity,
                EdgePricePaise = r.EdgePrice,
                Levels = (short)r.Levels,
                TotalQuantity = r.TotalQuantity,
                TotalOrders = r.TotalOrders,
                Raw = raw,
                ResponseCode = r.Code is { } code ? (short)Math.Clamp(code, short.MinValue, short.MaxValue) : null,
                ReasonCode = r.Reason,
                Note = r.Note is { Length: > 120 } note ? note[..120] : r.Note,
            });
        }

        return rows;
    }

    /// <summary>A session's rows by kind and side ("change bid"), and the first and last arrival.</summary>
    public async Task<DhanDepth200DayCounts> CountsAsync(DateOnly session, CancellationToken cancellationToken = default)
    {
        var groups = await _db.DhanDepth200Updates.AsNoTracking()
            .Where(u => u.SessionDate == session)
            .GroupBy(u => new { u.Kind, u.Side })
            .Select(g => new { g.Key.Kind, g.Key.Side, Count = g.Count(), First = g.Min(u => u.ReceivedUtc), Last = g.Max(u => u.ReceivedUtc) })
            .ToListAsync(cancellationToken);
        var symbol = await _db.DhanDepth200Updates.AsNoTracking()
            .Where(u => u.SessionDate == session)
            .OrderByDescending(u => u.ReceivedUtc)
            .Select(u => u.Symbol)
            .FirstOrDefaultAsync(cancellationToken);
        return new DhanDepth200DayCounts(
            groups.ToDictionary(g => g.Side.Length == 0 ? g.Kind : $"{g.Kind} {g.Side}", g => g.Count, StringComparer.Ordinal),
            groups.Count == 0 ? null : groups.Min(g => g.First),
            groups.Count == 0 ? null : groups.Max(g => g.Last),
            symbol);
    }

    /// <summary>The security id last recorded, for a read that names none.</summary>
    public Task<long?> LatestSecurityIdAsync(CancellationToken cancellationToken = default) =>
        _db.DhanDepth200Updates.AsNoTracking()
            .OrderByDescending(u => u.ReceivedUtc)
            .Select(u => (long?)u.SecurityId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// One instrument from <paramref name="fromUtc"/> to <paramref name="toUtc"/>:
    /// each side's book as it stood at <paramref name="fromUtc"/> (rebuilt from the
    /// snapshot before it), and every row after it up to <paramref name="toUtc"/>,
    /// in order, at most <paramref name="maxRows"/>.
    /// </summary>
    /// <remarks>
    /// The read a footprint chart makes for a bar: the book at the bar's open,
    /// and every change inside it. Both are index range scans on the key
    /// (SecurityId, ReceivedUtc, …).
    /// </remarks>
    public async Task<DhanDepth200Range> ReadAsync(long securityId, DateTime fromUtc, DateTime toUtc, int maxRows, CancellationToken cancellationToken = default)
    {
        var bid = await BookAtAsync(securityId, DhanDepth200Sides.Bid, fromUtc, cancellationToken);
        var ask = await BookAtAsync(securityId, DhanDepth200Sides.Ask, fromUtc, cancellationToken);

        var updates = await _db.DhanDepth200Updates.AsNoTracking()
            .Where(u => u.SecurityId == securityId && u.ReceivedUtc > fromUtc && u.ReceivedUtc <= toUtc)
            .OrderBy(u => u.ReceivedUtc).ThenBy(u => u.Side).ThenBy(u => u.Seq)
            .Take(maxRows + 1)
            .ToListAsync(cancellationToken);
        bool truncated = updates.Count > maxRows;
        if (truncated) updates.RemoveAt(updates.Count - 1);

        var symbol = updates.FirstOrDefault()?.Symbol ?? bid?.Symbol ?? ask?.Symbol;
        return new DhanDepth200Range(securityId, symbol, fromUtc, toUtc, bid, ask, updates, truncated);
    }

    /// <summary>One side's book at a moment: the last snapshot at or before it, with the changes after it applied. Null with no snapshot in the lookback.</summary>
    public async Task<DhanDepth200Book?> BookAtAsync(long securityId, string side, DateTime atUtc, CancellationToken cancellationToken = default)
    {
        var since = atUtc - SnapshotLookback;
        var snapshot = await _db.DhanDepth200Updates.AsNoTracking()
            .Where(u => u.SecurityId == securityId && u.Side == side && u.Kind == DhanDepth200Kinds.Snapshot
                        && u.ReceivedUtc >= since && u.ReceivedUtc <= atUtc)
            .OrderByDescending(u => u.ReceivedUtc).ThenByDescending(u => u.Seq)
            .FirstOrDefaultAsync(cancellationToken);
        if (snapshot is null) return null;

        var changes = await _db.DhanDepth200Updates.AsNoTracking()
            .Where(u => u.SecurityId == securityId && u.Side == side && u.Kind == DhanDepth200Kinds.Change
                        && u.ReceivedUtc >= snapshot.ReceivedUtc && u.ReceivedUtc <= atUtc)
            .OrderBy(u => u.ReceivedUtc).ThenBy(u => u.Seq)
            .ToListAsync(cancellationToken);

        return DhanDepth200Book.Rebuild(snapshot, changes.Where(c => c.ReceivedUtc > snapshot.ReceivedUtc || c.Seq > snapshot.Seq));
    }

    /// <summary>
    /// The table's last 31 chunks (one a UTC day) on disk, newest first, with their
    /// sizes before and after compression. Empty where the database is not
    /// TimescaleDB (the unit tests' in-memory one).
    /// </summary>
    public async Task<IReadOnlyList<DhanDepth200ChunkSize>> ChunkSizesAsync(CancellationToken cancellationToken = default)
    {
        if (!_db.Database.IsRelational()) return [];
        const string sql = """
            SELECT c.range_start AS "DayStartUtc", c.is_compressed AS "Compressed", d.total_bytes AS "TotalBytes",
                   s.before_compression_total_bytes AS "BeforeCompressionBytes", s.after_compression_total_bytes AS "AfterCompressionBytes"
            FROM timescaledb_information.chunks c
            JOIN chunks_detailed_size('public.dhan_depth200_updates') d ON d.chunk_schema = c.chunk_schema AND d.chunk_name = c.chunk_name
            LEFT JOIN chunk_compression_stats('public.dhan_depth200_updates') s ON s.chunk_schema = c.chunk_schema AND s.chunk_name = c.chunk_name
            WHERE c.hypertable_schema = 'public' AND c.hypertable_name = 'dhan_depth200_updates'
            ORDER BY c.range_start DESC
            LIMIT 31
            """;
        return await _db.Database.SqlQueryRaw<DhanDepth200ChunkSize>(sql).ToListAsync(cancellationToken);
    }
}

/// <summary>
/// One side's book rebuilt from a snapshot and the changes after it, checked at
/// every step against the summary each row carries.
/// </summary>
public sealed class DhanDepth200Book
{
    private readonly SortedDictionary<int, (int Quantity, int Orders)> _levels = [];

    private DhanDepth200Book(string side, string symbol)
    {
        Side = side;
        Symbol = symbol;
    }

    public string Side { get; }

    public string Symbol { get; }

    /// <summary>When the snapshot the book starts from arrived.</summary>
    public DateTime SnapshotUtc { get; private set; }

    /// <summary>When the last row applied arrived.</summary>
    public DateTime ThroughUtc { get; private set; }

    /// <summary>The last row applied.</summary>
    public long LastSeq { get; private set; }

    /// <summary>Rows applied after the snapshot.</summary>
    public int ChangesApplied { get; private set; }

    /// <summary>
    /// False once a step disagreed with its row's summary, or a row was missing
    /// (<see cref="Problem"/> says which). The levels are then the best reading,
    /// not the book.
    /// </summary>
    public bool Verified => Problem is null;

    public string? Problem { get; private set; }

    public int Count => _levels.Count;

    /// <summary>The book's levels from the best price outwards, prices in paise.</summary>
    public IReadOnlyList<(int PricePaise, int Quantity, int Orders)> BestFirst()
    {
        var levels = _levels.Select(l => (l.Key, l.Value.Quantity, l.Value.Orders));
        return (Side == DhanDepth200Sides.Bid ? levels.Reverse() : levels).ToList();
    }

    /// <summary>The book a snapshot and the changes after it (in order) make.</summary>
    public static DhanDepth200Book Rebuild(DhanDepth200Update snapshot, IEnumerable<DhanDepth200Update> changesInOrder)
    {
        if (snapshot.Kind != DhanDepth200Kinds.Snapshot) throw new ArgumentException("A book starts from a snapshot.", nameof(snapshot));
        var book = new DhanDepth200Book(snapshot.Side, snapshot.Symbol) { SnapshotUtc = snapshot.ReceivedUtc };
        book.Apply(snapshot);
        foreach (var change in changesInOrder) book.Apply(change);
        return book;
    }

    /// <summary>Applies one row of this side: a snapshot replaces the book, a change moves its levels.</summary>
    public void Apply(DhanDepth200Update row)
    {
        if (row.Side != Side) throw new ArgumentException($"A {row.Side} row does not belong to the {Side} book.", nameof(row));

        if (row.Kind == DhanDepth200Kinds.Snapshot)
        {
            _levels.Clear();
            SnapshotUtc = row.ReceivedUtc;
            ChangesApplied = 0;
            Problem = null;
        }
        else if (row.Kind == DhanDepth200Kinds.Change)
        {
            if (row.Seq != LastSeq + 1)
                Problem ??= $"the {Side} row with seq {row.Seq} follows seq {LastSeq}: a row in between is missing";
            ChangesApplied++;
        }
        else
        {
            return;
        }

        for (int i = 0; i < row.PricesPaise.Length; i++)
        {
            if (row.Quantities[i] == 0) _levels.Remove(row.PricesPaise[i]);
            else _levels[row.PricesPaise[i]] = (row.Quantities[i], row.Orders[i]);
        }

        LastSeq = row.Seq;
        ThroughUtc = row.ReceivedUtc;

        long total = 0;
        foreach (var level in _levels.Values) total += level.Quantity;
        int? best = _levels.Count == 0 ? null : Side == DhanDepth200Sides.Bid ? _levels.Keys.Last() : _levels.Keys.First();
        if (_levels.Count != row.Levels || total != row.TotalQuantity || best != row.BestPricePaise)
        {
            Problem ??= string.Create(CultureInfo.InvariantCulture,
                $"after the {Side} row with seq {row.Seq} the rebuilt book has {_levels.Count} levels, {total} quantity and best {best?.ToString(CultureInfo.InvariantCulture) ?? "none"}, where the row says {row.Levels}, {row.TotalQuantity} and {row.BestPricePaise?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
        }
    }
}
