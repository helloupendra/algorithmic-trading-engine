using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>One minute bar as the recorder posts it (<c>POST /api/Dhan/global/rows</c>).</summary>
public sealed record DhanGlobalBarIn(
    long SecurityId,
    string Ticker,
    DateTime BarStartUtc,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long DayVolume,
    int Updates,
    DateTime LastTradeUtc,
    DateTime LastReceivedUtc);

/// <summary>One listing's session so far, as the recorder posts it. Every field it has not seen yet is null.</summary>
public sealed record DhanGlobalSessionIn(
    long SecurityId,
    string Ticker,
    decimal? PrevClose = null,
    decimal? Open = null,
    decimal? High = null,
    decimal? Low = null,
    decimal? Close = null,
    DateTime? FirstTradeUtc = null,
    DateTime? LastTradeUtc = null,
    long? DayVolume = null,
    decimal? DhanOpen = null,
    decimal? DhanHigh = null,
    decimal? DhanLow = null,
    decimal? DhanClose = null,
    DateTime? DhanOhlcReceivedUtc = null,
    decimal? UpperCircuit = null,
    decimal? LowerCircuit = null,
    decimal? High52Week = null,
    decimal? Low52Week = null,
    string? TradeTimeReading = null);

/// <summary>A post from the recorder: one US session's closed minutes, and the listings' sessions that changed.</summary>
public sealed record DhanGlobalBatch(DateOnly Session, IReadOnlyList<DhanGlobalBarIn>? Bars, IReadOnlyList<DhanGlobalSessionIn>? Sessions);

/// <summary>A batch refused as a whole, with why.</summary>
public sealed class DhanGlobalBatchException(string message) : ArgumentException(message);

/// <summary>A night's stored bars: how many, of how many listings, first and last minute.</summary>
public sealed record DhanGlobalNightCounts(int Bars, int Listings, DateTime? FirstBarUtc, DateTime? LastBarUtc, int Sessions);

/// <summary>One chunk (one UTC day) of the bars table on disk, from TimescaleDB.</summary>
public sealed record DhanGlobalChunkSize(DateTime DayStartUtc, bool Compressed, long? TotalBytes, long? BeforeCompressionBytes, long? AfterCompressionBytes);

/// <summary>
/// Writes the night recorder's bars and sessions, merging what a restart or a
/// repeated post sends twice, and reads them back.
/// </summary>
/// <remarks>
/// A minute or a session can arrive twice: a post whose answer was lost is sent
/// again, and a recorder started again in the same minute builds that minute from
/// the packets it sees. Both are merged, never duplicated: the high is the higher,
/// the low the lower, the close the one with the later trade, the open the one
/// stored first (an earlier process saw the earlier trades). Writing the same post
/// twice changes nothing.
/// </remarks>
public sealed class DhanGlobalStore
{
    /// <summary>The most bars one post may carry: twenty listings send twenty a minute.</summary>
    public const int MaxBatch = 5000;

    /// <summary>The most sessions one post may carry.</summary>
    public const int MaxSessions = 500;

    private readonly TradingDbContext _db;

    public DhanGlobalStore(TradingDbContext db) => _db = db;

    /// <summary>Validates the whole batch first, then stores it in one save; returns the bars and sessions written or merged.</summary>
    /// <exception cref="DhanGlobalBatchException">The batch is refused as a whole; nothing was stored.</exception>
    public async Task<(int Bars, int Sessions)> StoreAsync(DhanGlobalBatch batch, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var (bars, sessions) = ToRows(batch, nowUtc);
        if (bars.Count == 0 && sessions.Count == 0) return (0, 0);

        if (bars.Count > 0)
        {
            var ids = bars.Select(b => b.SecurityId).Distinct().ToList();
            var from = bars.Min(b => b.BarStartUtc);
            var to = bars.Max(b => b.BarStartUtc);
            var stored = (await _db.DhanGlobalBars
                    .Where(b => ids.Contains(b.SecurityId) && b.BarStartUtc >= from && b.BarStartUtc <= to)
                    .ToListAsync(cancellationToken))
                .ToDictionary(b => (b.SecurityId, b.BarStartUtc));
            foreach (var bar in bars)
            {
                if (stored.TryGetValue((bar.SecurityId, bar.BarStartUtc), out var existing)) Merge(existing, bar);
                else
                {
                    _db.DhanGlobalBars.Add(bar);
                    stored[(bar.SecurityId, bar.BarStartUtc)] = bar;
                }
            }
        }

        if (sessions.Count > 0)
        {
            var ids = sessions.Select(s => s.SecurityId).ToList();
            var stored = (await _db.DhanGlobalSessions
                    .Where(s => s.SessionDate == batch.Session && ids.Contains(s.SecurityId))
                    .ToListAsync(cancellationToken))
                .ToDictionary(s => s.SecurityId);
            foreach (var session in sessions)
            {
                if (stored.TryGetValue(session.SecurityId, out var existing)) Merge(existing, session);
                else _db.DhanGlobalSessions.Add(session);
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
        _db.ChangeTracker.Clear();
        return (bars.Count, sessions.Count);
    }

    /// <summary>The rows a batch becomes, its pairing with NSE taken from the catalogue. Public for tests.</summary>
    public static (List<DhanGlobalBar> Bars, List<DhanGlobalSession> Sessions) ToRows(DhanGlobalBatch batch, DateTime nowUtc)
    {
        var barsIn = batch.Bars ?? [];
        var sessionsIn = batch.Sessions ?? [];
        if (barsIn.Count > MaxBatch) throw new DhanGlobalBatchException($"At most {MaxBatch} bars per post; this one has {barsIn.Count}.");
        if (sessionsIn.Count > MaxSessions) throw new DhanGlobalBatchException($"At most {MaxSessions} sessions per post; this one has {sessionsIn.Count}.");
        var today = UsEquityCalendar.NewYorkDate(nowUtc);
        if (batch.Session < today.AddDays(-7) || batch.Session > today.AddDays(1))
            throw new DhanGlobalBatchException($"Session {batch.Session:yyyy-MM-dd} is not a recent New York date.");

        var bars = new List<DhanGlobalBar>(barsIn.Count);
        var keys = new HashSet<(long, DateTime)>();
        for (int i = 0; i < barsIn.Count; i++)
        {
            var b = barsIn[i];
            string Where(string what) => $"Bar {i}: {what}";
            Listing(b.SecurityId, b.Ticker, Where);
            var start = Utc(b.BarStartUtc);
            if (start.Ticks % TimeSpan.TicksPerMinute != 0) throw new DhanGlobalBatchException(Where("barStartUtc is not a whole minute."));
            if (UsEquityCalendar.NewYorkDate(start) != batch.Session)
                throw new DhanGlobalBatchException(Where($"the minute {start:HH:mm} UTC is not in the session of {batch.Session:yyyy-MM-dd}."));
            if (b.Low <= 0 || b.Low > b.High || b.Open < b.Low || b.Open > b.High || b.Close < b.Low || b.Close > b.High)
                throw new DhanGlobalBatchException(Where("prices must be positive with low ≤ open, close ≤ high."));
            if (b.DayVolume < 0 || b.Updates < 1) throw new DhanGlobalBatchException(Where("dayVolume must not be negative and updates at least 1."));
            if (!keys.Add((b.SecurityId, start))) throw new DhanGlobalBatchException(Where("the same listing and minute as an earlier bar."));

            bars.Add(new DhanGlobalBar
            {
                BarStartUtc = start,
                SecurityId = b.SecurityId,
                SessionDate = batch.Session,
                Ticker = b.Ticker.Trim().ToUpperInvariant(),
                Open = Price(b.Open),
                High = Price(b.High),
                Low = Price(b.Low),
                Close = Price(b.Close),
                DayVolume = b.DayVolume,
                Updates = b.Updates,
                LastTradeUtc = Utc(b.LastTradeUtc),
                LastReceivedUtc = Utc(b.LastReceivedUtc),
            });
        }

        var sessions = new List<DhanGlobalSession>(sessionsIn.Count);
        var ids = new HashSet<long>();
        for (int i = 0; i < sessionsIn.Count; i++)
        {
            var s = sessionsIn[i];
            string Where(string what) => $"Session {i}: {what}";
            Listing(s.SecurityId, s.Ticker, Where);
            if (!ids.Add(s.SecurityId)) throw new DhanGlobalBatchException(Where("the same listing as an earlier session."));
            if (new[] { s.PrevClose, s.Open, s.High, s.Low, s.Close, s.DhanOpen, s.DhanHigh, s.DhanLow, s.DhanClose, s.UpperCircuit, s.LowerCircuit, s.High52Week, s.Low52Week }
                .Any(p => p is <= 0))
                throw new DhanGlobalBatchException(Where("a price is zero or negative; send null for one not seen."));
            if (s.High < s.Low) throw new DhanGlobalBatchException(Where("high is below low."));

            string ticker = s.Ticker.Trim().ToUpperInvariant();
            var pick = DhanGlobalCatalogue.ByTicker(ticker);
            sessions.Add(new DhanGlobalSession
            {
                SessionDate = batch.Session,
                SecurityId = s.SecurityId,
                Ticker = ticker,
                Role = pick?.Role ?? DhanGlobalRoles.UsContext,
                NseSymbol = pick?.NseSymbol,
                NseSharesPerUnit = pick?.NseSharesPerUnit,
                PrevClose = Price(s.PrevClose),
                Open = Price(s.Open),
                High = Price(s.High),
                Low = Price(s.Low),
                Close = Price(s.Close),
                FirstTradeUtc = Utc(s.FirstTradeUtc),
                LastTradeUtc = Utc(s.LastTradeUtc),
                DayVolume = s.DayVolume is < 0 ? null : s.DayVolume,
                DhanOpen = Price(s.DhanOpen),
                DhanHigh = Price(s.DhanHigh),
                DhanLow = Price(s.DhanLow),
                DhanClose = Price(s.DhanClose),
                DhanOhlcReceivedUtc = Utc(s.DhanOhlcReceivedUtc),
                UpperCircuit = Price(s.UpperCircuit),
                LowerCircuit = Price(s.LowerCircuit),
                High52Week = Price(s.High52Week),
                Low52Week = Price(s.Low52Week),
                TradeTimeReading = s.TradeTimeReading is { Length: > 0 } reading ? reading[..Math.Min(16, reading.Length)] : null,
                UpdatedUtc = nowUtc,
            });
        }

        return (bars, sessions);
    }

    /// <summary>A stored bar after the same minute came again: high and low widen, the close follows the later trade.</summary>
    public static void Merge(DhanGlobalBar stored, DhanGlobalBar incoming)
    {
        stored.High = Math.Max(stored.High, incoming.High);
        stored.Low = Math.Min(stored.Low, incoming.Low);
        if (incoming.LastTradeUtc > stored.LastTradeUtc)
        {
            stored.Close = incoming.Close;
            stored.LastTradeUtc = incoming.LastTradeUtc;
            stored.LastReceivedUtc = incoming.LastReceivedUtc;
        }

        stored.DayVolume = Math.Max(stored.DayVolume, incoming.DayVolume);
        // A repeated post carries the same count; a second process's part of the
        // minute is not added, so this is the fuller of the two, a lower bound.
        stored.Updates = Math.Max(stored.Updates, incoming.Updates);
    }

    /// <summary>A stored session after a later post: what was not known is filled in, the close follows the later trade.</summary>
    public static void Merge(DhanGlobalSession stored, DhanGlobalSession incoming)
    {
        stored.PrevClose = incoming.PrevClose ?? stored.PrevClose;
        if (incoming.FirstTradeUtc is { } first && (stored.FirstTradeUtc is null || first < stored.FirstTradeUtc))
        {
            stored.FirstTradeUtc = first;
            stored.Open = incoming.Open;
        }

        stored.High = Max(stored.High, incoming.High);
        stored.Low = Min(stored.Low, incoming.Low);
        if (incoming.LastTradeUtc is { } last && (stored.LastTradeUtc is null || last >= stored.LastTradeUtc))
        {
            stored.LastTradeUtc = last;
            stored.Close = incoming.Close;
        }

        stored.DayVolume = stored.DayVolume is null ? incoming.DayVolume : incoming.DayVolume is null ? stored.DayVolume : Math.Max(stored.DayVolume.Value, incoming.DayVolume.Value);
        if (incoming.DhanOhlcReceivedUtc is { } ohlc && (stored.DhanOhlcReceivedUtc is null || ohlc >= stored.DhanOhlcReceivedUtc))
        {
            stored.DhanOhlcReceivedUtc = ohlc;
            stored.DhanOpen = incoming.DhanOpen;
            stored.DhanHigh = incoming.DhanHigh;
            stored.DhanLow = incoming.DhanLow;
            stored.DhanClose = incoming.DhanClose;
        }

        stored.UpperCircuit = incoming.UpperCircuit ?? stored.UpperCircuit;
        stored.LowerCircuit = incoming.LowerCircuit ?? stored.LowerCircuit;
        stored.High52Week = incoming.High52Week ?? stored.High52Week;
        stored.Low52Week = incoming.Low52Week ?? stored.Low52Week;
        stored.TradeTimeReading = incoming.TradeTimeReading ?? stored.TradeTimeReading;
        stored.Role = incoming.Role;
        stored.NseSymbol = incoming.NseSymbol;
        stored.NseSharesPerUnit = incoming.NseSharesPerUnit;
        stored.UpdatedUtc = incoming.UpdatedUtc;
    }

    /// <summary>A night's bars counted, and its session rows.</summary>
    public async Task<DhanGlobalNightCounts> CountsAsync(DateOnly session, CancellationToken cancellationToken = default)
    {
        var bars = await _db.DhanGlobalBars.AsNoTracking()
            .Where(b => b.SessionDate == session)
            .GroupBy(b => b.SecurityId)
            .Select(g => new { Count = g.Count(), First = g.Min(b => b.BarStartUtc), Last = g.Max(b => b.BarStartUtc) })
            .ToListAsync(cancellationToken);
        int sessions = await _db.DhanGlobalSessions.AsNoTracking().CountAsync(s => s.SessionDate == session, cancellationToken);
        return new DhanGlobalNightCounts(
            bars.Sum(b => b.Count), bars.Count,
            bars.Count == 0 ? null : bars.Min(b => b.First),
            bars.Count == 0 ? null : bars.Max(b => b.Last),
            sessions);
    }

    /// <summary>A session's rows, every listing, by ticker.</summary>
    public async Task<IReadOnlyList<DhanGlobalSession>> SessionsAsync(DateOnly session, CancellationToken cancellationToken = default) =>
        await _db.DhanGlobalSessions.AsNoTracking()
            .Where(s => s.SessionDate == session)
            .OrderBy(s => s.Ticker)
            .ToListAsync(cancellationToken);

    /// <summary>The latest session date with rows, on or before <paramref name="onOrBefore"/>.</summary>
    public Task<DateOnly?> LatestSessionAsync(DateOnly onOrBefore, CancellationToken cancellationToken = default) =>
        _db.DhanGlobalSessions.AsNoTracking()
            .Where(s => s.SessionDate <= onOrBefore)
            .OrderByDescending(s => s.SessionDate)
            .Select(s => (DateOnly?)s.SessionDate)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>One listing's bars in a session, by ticker, in time order.</summary>
    public async Task<IReadOnlyList<DhanGlobalBar>> BarsAsync(string ticker, DateOnly session, CancellationToken cancellationToken = default)
    {
        string name = (ticker ?? string.Empty).Trim().ToUpperInvariant();
        return await _db.DhanGlobalBars.AsNoTracking()
            .Where(b => b.Ticker == name && b.SessionDate == session)
            .OrderBy(b => b.BarStartUtc)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The bars table's last 31 chunks (one a UTC day) on disk, newest first, before
    /// and after compression. Empty where the database is not TimescaleDB.
    /// </summary>
    public async Task<IReadOnlyList<DhanGlobalChunkSize>> ChunkSizesAsync(CancellationToken cancellationToken = default)
    {
        if (!_db.Database.IsRelational()) return [];
        const string sql = """
            SELECT c.range_start AS "DayStartUtc", c.is_compressed AS "Compressed", d.total_bytes AS "TotalBytes",
                   s.before_compression_total_bytes AS "BeforeCompressionBytes", s.after_compression_total_bytes AS "AfterCompressionBytes"
            FROM timescaledb_information.chunks c
            JOIN chunks_detailed_size('public.dhan_global_bars') d ON d.chunk_schema = c.chunk_schema AND d.chunk_name = c.chunk_name
            LEFT JOIN chunk_compression_stats('public.dhan_global_bars') s ON s.chunk_schema = c.chunk_schema AND s.chunk_name = c.chunk_name
            WHERE c.hypertable_schema = 'public' AND c.hypertable_name = 'dhan_global_bars'
            ORDER BY c.range_start DESC
            LIMIT 31
            """;
        return await _db.Database.SqlQueryRaw<DhanGlobalChunkSize>(sql).ToListAsync(cancellationToken);
    }

    private static void Listing(long securityId, string? ticker, Func<string, string> where)
    {
        if (securityId <= 0) throw new DhanGlobalBatchException(where("no security id."));
        if (string.IsNullOrWhiteSpace(ticker) || ticker.Trim().Length > 16) throw new DhanGlobalBatchException(where("the ticker is missing or longer than 16 characters."));
    }

    /// <summary>Dhan's float32 prices to four decimals, as the columns keep them.</summary>
    private static decimal Price(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    private static decimal? Price(decimal? value) => value is { } v ? Price(v) : null;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value.ToUniversalTime(), DateTimeKind.Utc);

    private static DateTime? Utc(DateTime? value) => value is { } v ? Utc(v) : null;

    private static decimal? Max(decimal? a, decimal? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private static decimal? Min(decimal? a, decimal? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);
}
