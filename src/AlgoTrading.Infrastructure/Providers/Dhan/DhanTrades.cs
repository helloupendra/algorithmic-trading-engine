using System.Globalization;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>
/// When the trades recorder runs, and on which contract: the 200-level depth
/// recorder's plan (<see cref="DhanDepth200Schedule"/>), so the two record the
/// same contract on the same legs and a footprint has the trades and the book of
/// one instrument, except that the day's first leg starts fifteen minutes before
/// the open instead of two.
/// </summary>
/// <remarks>
/// <para>
/// The earlier start is for the futures' pre-open call auction, whose matched
/// trade prints before 09:15; whether Dhan's feed carries it for the future is
/// not verified yet. The rest is the depth recorder's: the derivatives session
/// from the session service (FO), two minutes after its close (15:47 from 7 Dec
/// 2026), holidays and special sessions from the exchange calendar, and on the
/// near month's expiry day from 7 Dec the expiring future to 15:31, then the next
/// month to the end. The start and retry rules are the depth recorder's too, with
/// a day of their own (<see cref="DhanTradesState"/>), so neither recorder's
/// failures use up the other's starts.
/// </para>
/// </remarks>
public static class DhanTradesSchedule
{
    /// <summary>The socket opens this long before the open (09:00 for a 09:15 open).</summary>
    public static readonly TimeSpan ConnectBeforeOpen = TimeSpan.FromMinutes(15);

    /// <summary>Processes allowed per leg, as for the depth recorder: at most sixty connects a day.</summary>
    public const int MaxStartsPerLeg = DhanDepth200Schedule.MaxStartsPerLeg;

    /// <summary>The day's plan, or null on a day the derivatives do not trade. Arguments as <see cref="DhanDepth200Schedule.PlanOn"/>.</summary>
    public static DhanDepth200Plan? PlanOn(
        DateOnly day, bool isTradingDay, DateTime openUtc, DateTime closeUtc, DateTime expiringCloseUtc,
        IReadOnlyList<DhanDepth200Contract> futures)
    {
        var plan = DhanDepth200Schedule.PlanOn(day, isTradingDay, openUtc, closeUtc, expiringCloseUtc, futures);
        if (plan is not { Legs.Count: > 0 }) return plan;
        return plan with { Legs = [plan.Legs[0] with { FromUtc = openUtc - ConnectBeforeOpen }, .. plan.Legs.Skip(1)] };
    }

    /// <summary>The leg that is on at <paramref name="nowUtc"/>, if any.</summary>
    public static DhanDepth200Leg? LegAt(DateTime nowUtc, DhanDepth200Plan? plan) => DhanDepth200Schedule.LegAt(nowUtc, plan);

    /// <summary>The least time between a leg's start number <paramref name="starts"/> and the next: 1, 2, 4, 8, 16 minutes.</summary>
    public static TimeSpan RetryAfter(int starts) => DhanDepth200Schedule.RetryAfter(starts);

    /// <summary>Whether to start a recorder for <paramref name="leg"/> now.</summary>
    public static bool Due(DateTime nowUtc, DhanDepth200Leg? leg, DhanDepth200LegRecord record, bool stoppedToday)
        => DhanDepth200Schedule.Due(nowUtc, leg, record, stoppedToday);

    /// <summary>
    /// What a process's exit code means. <c>market_data/live/dhan_trades.py</c>
    /// uses the depth recorder's numbers: change all three together.
    /// </summary>
    public static DhanDepth200Exit ReadExit(int? exitCode) => DhanDepth200Schedule.ReadExit(exitCode);
}

/// <summary>
/// The trades recorder's day: the same bookkeeping as the depth recorder's (each
/// leg's starts, the day's stop after a refusal, the once-a-day messages), in a
/// singleton of its own.
/// </summary>
public sealed class DhanTradesState : DhanDepth200State;

/// <summary>The recorder's command line: the contract with <c>market_data/live/dhan_trades.py</c>.</summary>
public static class DhanTradesCommand
{
    public const string Module = "market_data.live.dhan_trades";

    public static IReadOnlyList<string> Arguments(DateOnly session, DhanDepth200Leg leg) =>
    [
        "-m", Module,
        "--session", session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "--segment", leg.Contract.Segment,
        "--security-id", leg.Contract.SecurityId.ToString(CultureInfo.InvariantCulture),
        "--symbol", leg.Contract.Symbol,
        "--until", leg.UntilUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
    ];
}

/// <summary>
/// One row as the recorder posts it (<c>POST /api/Dhan/trades/rows</c>; <c>Tape.take</c>
/// in <c>dhan_trades.py</c>). Prices in paise; a field the packet did not carry is absent.
/// </summary>
public sealed record DhanTradeRowIn(
    DateTime ReceivedUtc,
    string Kind,
    long Seq,
    int Connection,
    int? Code = null,
    int? Price = null,
    int? Quantity = null,
    long? TradeTime = null,
    DateTime? TradeUtc = null,
    long? Volume = null,
    long? VolumeDelta = null,
    int? AvgPrice = null,
    long? BuyQuantity = null,
    long? SellQuantity = null,
    int? Bid = null,
    int? BidQuantity = null,
    int? Ask = null,
    int? AskQuantity = null,
    int? PriorBid = null,
    int? PriorAsk = null,
    string? Raw = null,
    int? Reason = null,
    string? Note = null);

/// <summary>A post of rows, all of one instrument and session.</summary>
public sealed record DhanTradesBatch(DateOnly Session, string? Symbol, string? Segment, long SecurityId, IReadOnlyList<DhanTradeRowIn>? Rows);

/// <summary>A batch refused as a whole, with why.</summary>
public sealed class DhanTradesBatchException(string message) : ArgumentException(message);

/// <summary>
/// One contract's stored day: rows by kind, when the first and last arrived, and
/// how much of its volume has a price. <see cref="MergedPackets"/> are trade rows
/// whose volume delta is more than their last trade's quantity: packets that
/// carried several trades as one delta.
/// </summary>
public sealed record DhanTradesContractDay(
    long SecurityId,
    string Symbol,
    IReadOnlyDictionary<string, int> Rows,
    DateTime FirstUtc,
    DateTime LastUtc,
    long? LastVolume,
    long VolumePlaced,
    int MergedPackets,
    long MergedVolume,
    int UnplacedTrades);

/// <summary>One instrument recorded on a session: its rows, and when the first and last arrived.</summary>
public sealed record DhanTradesContractOnDay(long SecurityId, string Symbol, DateTime FirstUtc, DateTime LastUtc, int Rows);

/// <summary>One chunk (one UTC day) of the table on disk, from TimescaleDB.</summary>
public sealed record DhanTradesChunkSize(DateTime DayStartUtc, bool Compressed, long? TotalBytes, long? BeforeCompressionBytes, long? AfterCompressionBytes);

/// <summary>One instrument's rows in a time range, in order.</summary>
public sealed record DhanTradesRange(long SecurityId, string? Symbol, DateTime FromUtc, DateTime ToUtc, IReadOnlyList<DhanTradePacket> Rows, bool Truncated);

/// <summary>Writes the trades recorder's rows, and reads them back.</summary>
public sealed class DhanTradesStore
{
    /// <summary>The most rows one post may carry. The recorder sends about two seconds' worth at a time.</summary>
    public const int MaxBatch = 5000;

    /// <summary>The longest packet kept: Dhan's are 162 bytes at most; a frame the parser could not split is kept whole, up to this.</summary>
    public const int MaxRawBytes = 16 * 1024;

    /// <summary>Dhan sends the last traded quantity as 16 bits.</summary>
    public const int MaxLastQuantity = ushort.MaxValue;

    /// <summary>The packets a trade row can come from: a Quote (4) or a Full (8) packet.</summary>
    public static readonly IReadOnlySet<int> TradeCodes = new HashSet<int> { 4, 8 };

    /// <summary>
    /// The segments the recorder takes: those whose instruments trade, with prices
    /// in whole paise (the currency segments tick in quarter paise).
    /// </summary>
    private static readonly HashSet<string> Segments = new(StringComparer.Ordinal)
    {
        DhanInstruments.NseEquity, DhanInstruments.NseFno, DhanInstruments.BseEquity, DhanInstruments.BseFno, DhanInstruments.McxCommodity,
    };

    private readonly TradingDbContext _db;

    public DhanTradesStore(TradingDbContext db) => _db = db;

    /// <summary>
    /// Validates the whole batch first, then stores what is not stored yet in one
    /// save; returns the rows written. A batch posted twice (an answer lost after
    /// the save) stores nothing the second time.
    /// </summary>
    /// <exception cref="DhanTradesBatchException">The batch is refused as a whole; nothing was stored.</exception>
    public async Task<int> StoreAsync(DhanTradesBatch batch, CancellationToken cancellationToken = default)
    {
        var rows = ToRows(batch);
        if (rows.Count == 0) return 0;

        var from = rows.Min(r => r.ReceivedUtc);
        var to = rows.Max(r => r.ReceivedUtc);
        var stored = (await _db.DhanTradePackets.AsNoTracking()
                .Where(p => p.SecurityId == batch.SecurityId && p.ReceivedUtc >= from && p.ReceivedUtc <= to)
                .Select(p => new { p.ReceivedUtc, p.Seq })
                .ToListAsync(cancellationToken))
            .Select(k => (k.ReceivedUtc, k.Seq))
            .ToHashSet();
        var fresh = rows.Where(r => !stored.Contains((r.ReceivedUtc, r.Seq))).ToList();
        if (fresh.Count == 0) return 0;

        _db.DhanTradePackets.AddRange(fresh);
        await _db.SaveChangesAsync(cancellationToken);
        _db.ChangeTracker.Clear();
        return fresh.Count;
    }

    /// <summary>The rows a batch becomes. Public for tests.</summary>
    public static List<DhanTradePacket> ToRows(DhanTradesBatch batch)
    {
        var items = batch.Rows ?? [];
        if (items.Count > MaxBatch) throw new DhanTradesBatchException($"At most {MaxBatch} rows per post; this one has {items.Count}.");
        if (batch.SecurityId <= 0) throw new DhanTradesBatchException("The batch names no security id.");
        if (batch.Segment is null || !Segments.Contains(batch.Segment))
            throw new DhanTradesBatchException($"Segment \"{batch.Segment}\" is not one the trades recorder records ({string.Join(", ", Segments)}).");
        if (string.IsNullOrWhiteSpace(batch.Symbol) || batch.Symbol.Length > 64)
            throw new DhanTradesBatchException("The batch's symbol is missing or longer than 64 characters.");

        var rows = new List<DhanTradePacket>(items.Count);
        var keys = new HashSet<(DateTime, long)>();
        for (int i = 0; i < items.Count; i++)
        {
            var r = items[i];
            string Where(string what) => $"Row {i}: {what}";

            if (!DhanTradePacketKinds.All.Contains(r.Kind))
                throw new DhanTradesBatchException(Where($"kind \"{r.Kind}\" is not one of {string.Join(", ", DhanTradePacketKinds.All)}."));
            if (r.Seq < 1 || r.Connection is < 1 or > short.MaxValue)
                throw new DhanTradesBatchException(Where("seq and connection count from 1."));
            if (r.Code is < short.MinValue or > short.MaxValue)
                throw new DhanTradesBatchException(Where("the response code is out of range."));

            bool snapshot = r.Kind == DhanTradePacketKinds.Snapshot;
            if (snapshot || r.Kind == DhanTradePacketKinds.Trade)
            {
                if (r.Code is not { } code || !TradeCodes.Contains(code))
                    throw new DhanTradesBatchException(Where($"a {r.Kind} comes from a Quote (4) or Full (8) packet."));
                if (r.Volume is not { } volume || volume < 0)
                    throw new DhanTradesBatchException(Where($"a {r.Kind} carries the day's volume, 0 or more."));
                if (snapshot && (r.VolumeDelta is not null || r.PriorBid is not null || r.PriorAsk is not null))
                    throw new DhanTradesBatchException(Where("a snapshot has no volume delta and no prior quote: nothing before it on its connection."));
                if (r.VolumeDelta is { } delta && (delta < 0 || delta > volume))
                    throw new DhanTradesBatchException(Where("the volume delta must be between 0 and the day's volume."));
                if (r.Quantity is < 0 or > MaxLastQuantity)
                    throw new DhanTradesBatchException(Where($"the last traded quantity must be 0 to {MaxLastQuantity}."));
                if (r.Price <= 0 || r.AvgPrice <= 0 || r.Bid <= 0 || r.Ask <= 0 || r.PriorBid <= 0 || r.PriorAsk <= 0)
                    throw new DhanTradesBatchException(Where("a price, where there is one, is positive."));
                if (r.TradeTime < 0 || r.BuyQuantity < 0 || r.SellQuantity < 0 || r.BidQuantity < 0 || r.AskQuantity < 0)
                    throw new DhanTradesBatchException(Where("times and quantities are not negative."));
            }

            byte[]? raw = null;
            if (r.Raw is not null)
            {
                try
                {
                    raw = Convert.FromBase64String(r.Raw);
                }
                catch (FormatException)
                {
                    throw new DhanTradesBatchException(Where("raw is not base64."));
                }
                if (raw.Length == 0 || raw.Length > MaxRawBytes)
                    throw new DhanTradesBatchException(Where($"raw holds {raw.Length} bytes; 1 to {MaxRawBytes} are kept."));
            }
            else if (r.Kind is DhanTradePacketKinds.Disconnect or DhanTradePacketKinds.Unknown)
            {
                throw new DhanTradesBatchException(Where($"a {r.Kind} row is kept for its bytes, and has none."));
            }

            var received = DateTime.SpecifyKind(r.ReceivedUtc.ToUniversalTime(), DateTimeKind.Utc);
            if (!keys.Add((received, r.Seq)))
                throw new DhanTradesBatchException(Where("the same time and seq as an earlier row."));

            rows.Add(new DhanTradePacket
            {
                ReceivedUtc = received,
                SessionDate = batch.Session,
                SecurityId = batch.SecurityId,
                ExchangeSegment = batch.Segment,
                Symbol = batch.Symbol.Trim(),
                Kind = r.Kind,
                Seq = r.Seq,
                Connection = (short)r.Connection,
                ResponseCode = r.Code is { } c ? (short)c : null,
                LastPricePaise = r.Price,
                LastQuantity = r.Quantity,
                TradeTimeRaw = r.TradeTime,
                TradeTimeUtc = r.TradeUtc is { } t ? DateTime.SpecifyKind(t.ToUniversalTime(), DateTimeKind.Utc) : null,
                Volume = r.Volume,
                VolumeDelta = r.VolumeDelta,
                AvgPricePaise = r.AvgPrice,
                TotalBuyQuantity = r.BuyQuantity,
                TotalSellQuantity = r.SellQuantity,
                BidPricePaise = r.Bid,
                BidQuantity = r.BidQuantity,
                AskPricePaise = r.Ask,
                AskQuantity = r.AskQuantity,
                PriorBidPaise = r.PriorBid,
                PriorAskPaise = r.PriorAsk,
                Raw = raw,
                ReasonCode = r.Reason,
                Note = r.Note is { Length: > 120 } note ? note[..120] : r.Note,
            });
        }

        return rows;
    }

    /// <summary>
    /// A session's rows, by contract: rows by kind, the first and last arrival,
    /// the day's volume at the last row, and how much of it the trade rows place.
    /// </summary>
    /// <remarks>
    /// Bounded by the IST day's time range as well as the session date, so
    /// TimescaleDB reads that day's chunk only, never every compressed one.
    /// </remarks>
    public async Task<IReadOnlyList<DhanTradesContractDay>> CountsAsync(DateOnly session, CancellationToken cancellationToken = default)
    {
        var from = IstTime.StartOfDayUtc(session);
        var to = IstTime.StartOfDayUtc(session.AddDays(1));
        var day = _db.DhanTradePackets.AsNoTracking()
            .Where(p => p.SessionDate == session && p.ReceivedUtc >= from && p.ReceivedUtc < to);

        var groups = await day
            .GroupBy(p => new { p.SecurityId, p.Kind })
            .Select(g => new
            {
                g.Key.SecurityId,
                g.Key.Kind,
                Count = g.Count(),
                First = g.Min(p => p.ReceivedUtc),
                Last = g.Max(p => p.ReceivedUtc),
                Placed = g.Sum(p => p.VolumeDelta ?? 0),
                Merged = g.Count(p => p.VolumeDelta > p.LastQuantity),
                MergedVolume = g.Sum(p => p.VolumeDelta > p.LastQuantity ? p.VolumeDelta ?? 0 : 0),
                Unplaced = g.Count(p => p.VolumeDelta == null),
            })
            .ToListAsync(cancellationToken);

        var contracts = new List<DhanTradesContractDay>();
        foreach (var contract in groups.GroupBy(g => g.SecurityId).OrderBy(c => c.Min(g => g.First)))
        {
            var last = await day
                .Where(p => p.SecurityId == contract.Key && p.Volume != null)
                .OrderByDescending(p => p.ReceivedUtc).ThenByDescending(p => p.Seq)
                .Select(p => new { p.Symbol, p.Volume })
                .FirstOrDefaultAsync(cancellationToken);
            var symbol = last?.Symbol ?? await day.Where(p => p.SecurityId == contract.Key).Select(p => p.Symbol).FirstAsync(cancellationToken);
            var trades = contract.FirstOrDefault(g => g.Kind == DhanTradePacketKinds.Trade);
            contracts.Add(new DhanTradesContractDay(
                contract.Key,
                symbol,
                contract.ToDictionary(g => g.Kind, g => g.Count, StringComparer.Ordinal),
                contract.Min(g => g.First),
                contract.Max(g => g.Last),
                last?.Volume,
                trades?.Placed ?? 0,
                trades?.Merged ?? 0,
                trades?.MergedVolume ?? 0,
                trades?.Unplaced ?? 0));
        }
        return contracts;
    }

    /// <summary>The security id last recorded, for a read that names none.</summary>
    public Task<long?> LatestSecurityIdAsync(CancellationToken cancellationToken = default) =>
        _db.DhanTradePackets.AsNoTracking()
            .OrderByDescending(p => p.ReceivedUtc)
            .Select(p => (long?)p.SecurityId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// One instrument's rows after <paramref name="fromUtc"/> up to
    /// <paramref name="toUtc"/>, in the order they arrived, at most
    /// <paramref name="maxRows"/>. A page cut short ends before the arrival time
    /// it would have split, so reading on from its last row's time loses nothing.
    /// </summary>
    /// <remarks>
    /// The read a footprint chart makes for a bar: every trade row inside it. A
    /// range scan on the key (SecurityId, ReceivedUtc, Seq); on a compressed day it
    /// reads only that instrument's batches.
    /// </remarks>
    public async Task<DhanTradesRange> ReadAsync(long securityId, DateTime fromUtc, DateTime toUtc, int maxRows, CancellationToken cancellationToken = default)
    {
        var rows = await _db.DhanTradePackets.AsNoTracking()
            .Where(p => p.SecurityId == securityId && p.ReceivedUtc > fromUtc && p.ReceivedUtc <= toUtc)
            .OrderBy(p => p.ReceivedUtc).ThenBy(p => p.Seq)
            .Take(maxRows + 1)
            .ToListAsync(cancellationToken);
        bool truncated = rows.Count > maxRows;
        if (truncated)
        {
            // The next page starts after this page's last arrival time, and the
            // packets of one frame share theirs: a page that cut through a frame
            // would lose the rest of it. So a cut time is left whole to the next
            // page, unless it is all this page holds.
            var cut = rows[maxRows].ReceivedUtc;
            rows.RemoveAt(rows.Count - 1);
            if (rows.Any(r => r.ReceivedUtc != cut)) rows.RemoveAll(r => r.ReceivedUtc == cut);
        }
        return new DhanTradesRange(securityId, rows.FirstOrDefault()?.Symbol, fromUtc, toUtc, rows, truncated);
    }

    /// <summary>The most rows one footprint reads: a session at ten trade packets a second is about 234 thousand.</summary>
    public const int MaxFootprintRows = 500_000;

    /// <summary>
    /// One instrument's snapshot and trade rows of a session up to
    /// <paramref name="toUtc"/>, in arrival order, with only the columns a
    /// footprint reads (<see cref="DhanFootprint"/>). From the session's start,
    /// whatever window is drawn: the tick rule and the volume counter need what
    /// came before it. <c>Truncated</c> when the session holds more than
    /// <see cref="MaxFootprintRows"/>.
    /// </summary>
    public async Task<(IReadOnlyList<DhanFootprintRow> Rows, bool Truncated)> FootprintRowsAsync(
        long securityId, DateOnly session, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var from = IstTime.StartOfDayUtc(session);
        var end = IstTime.StartOfDayUtc(session.AddDays(1));
        if (toUtc > end) toUtc = end;
        var rows = await _db.DhanTradePackets.AsNoTracking()
            .Where(p => p.SecurityId == securityId && p.ReceivedUtc >= from && p.ReceivedUtc < toUtc && p.SessionDate == session
                        && (p.Kind == DhanTradePacketKinds.Trade || p.Kind == DhanTradePacketKinds.Snapshot))
            .OrderBy(p => p.ReceivedUtc).ThenBy(p => p.Seq)
            .Take(MaxFootprintRows + 1)
            .Select(p => new DhanFootprintRow(p.ReceivedUtc, p.Seq, p.Kind, p.LastPricePaise, p.LastQuantity, p.TradeTimeUtc,
                p.Volume, p.VolumeDelta, p.PriorBidPaise, p.PriorAskPaise))
            .ToListAsync(cancellationToken);
        bool truncated = rows.Count > MaxFootprintRows;
        if (truncated) rows.RemoveAt(rows.Count - 1);
        return (rows, truncated);
    }

    /// <summary>The instruments recorded on a session, the one recorded last first (two on the near month's expiry day).</summary>
    public async Task<IReadOnlyList<DhanTradesContractOnDay>> ContractsOnAsync(DateOnly session, CancellationToken cancellationToken = default)
    {
        var from = IstTime.StartOfDayUtc(session);
        var to = IstTime.StartOfDayUtc(session.AddDays(1));
        var groups = await _db.DhanTradePackets.AsNoTracking()
            .Where(p => p.SessionDate == session && p.ReceivedUtc >= from && p.ReceivedUtc < to)
            .GroupBy(p => new { p.SecurityId, p.Symbol })
            .Select(g => new { g.Key.SecurityId, g.Key.Symbol, First = g.Min(p => p.ReceivedUtc), Last = g.Max(p => p.ReceivedUtc), Rows = g.Count() })
            .ToListAsync(cancellationToken);
        return groups
            .GroupBy(g => g.SecurityId)
            .Select(c =>
            {
                var latest = c.MaxBy(g => g.Last)!;
                return new DhanTradesContractOnDay(c.Key, latest.Symbol, c.Min(g => g.First), latest.Last, c.Sum(g => g.Rows));
            })
            .OrderByDescending(c => c.LastUtc)
            .ToList();
    }

    /// <summary>
    /// The lowest and highest price, in paise, one instrument traded at on each
    /// recorded session: the same rows a footprint takes its high and low from. A
    /// row with no trade time is the pre-open's count of what would match, at the
    /// day before's price (<see cref="DhanFootprint.Indicative"/>), and is no trade.
    /// </summary>
    public async Task<IReadOnlyDictionary<DateOnly, (int LowPaise, int HighPaise)>> RangesAsync(
        string symbol, DateOnly first, DateOnly last, CancellationToken cancellationToken = default)
    {
        var from = IstTime.StartOfDayUtc(first);
        var to = IstTime.StartOfDayUtc(last.AddDays(1));
        var days = await _db.DhanTradePackets.AsNoTracking()
            .Where(p => p.Symbol == symbol && p.ReceivedUtc >= from && p.ReceivedUtc < to
                        && p.Kind == DhanTradePacketKinds.Trade && p.VolumeDelta != null && p.TradeTimeUtc != null && p.LastPricePaise != null)
            .GroupBy(p => p.SessionDate)
            .Select(g => new { Day = g.Key, Low = g.Min(p => p.LastPricePaise!.Value), High = g.Max(p => p.LastPricePaise!.Value) })
            .ToListAsync(cancellationToken);
        return days.ToDictionary(d => d.Day, d => (d.Low, d.High));
    }

    /// <summary>
    /// The IST sessions with rows, newest first, at most <paramref name="max"/>.
    /// On TimescaleDB from the hypertable's chunks (one a UTC day, and a session's
    /// 09:00–15:47 IST lies inside the UTC day of the same date), so listing them
    /// never decompresses a day; elsewhere from the rows.
    /// </summary>
    public async Task<IReadOnlyList<DateOnly>> SessionsAsync(int max = 62, CancellationToken cancellationToken = default)
    {
        if (!_db.Database.IsRelational())
        {
            return await _db.DhanTradePackets.AsNoTracking()
                .Select(p => p.SessionDate).Distinct()
                .OrderByDescending(d => d).Take(max)
                .ToListAsync(cancellationToken);
        }
        const string sql = """
            SELECT (c.range_start AT TIME ZONE 'UTC')::date AS "Value"
            FROM timescaledb_information.chunks c
            WHERE c.hypertable_schema = 'public' AND c.hypertable_name = 'dhan_trade_packets'
            ORDER BY c.range_start DESC
            LIMIT {0}
            """;
        return await _db.Database.SqlQueryRaw<DateOnly>(sql, Math.Clamp(max, 1, 400)).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The table's last 31 chunks (one a UTC day) on disk, newest first, with their
    /// sizes before and after compression. Empty where the database is not
    /// TimescaleDB (the unit tests' in-memory one).
    /// </summary>
    public async Task<IReadOnlyList<DhanTradesChunkSize>> ChunkSizesAsync(CancellationToken cancellationToken = default)
    {
        if (!_db.Database.IsRelational()) return [];
        const string sql = """
            SELECT c.range_start AS "DayStartUtc", c.is_compressed AS "Compressed", d.total_bytes AS "TotalBytes",
                   s.before_compression_total_bytes AS "BeforeCompressionBytes", s.after_compression_total_bytes AS "AfterCompressionBytes"
            FROM timescaledb_information.chunks c
            JOIN chunks_detailed_size('public.dhan_trade_packets') d ON d.chunk_schema = c.chunk_schema AND d.chunk_name = c.chunk_name
            LEFT JOIN chunk_compression_stats('public.dhan_trade_packets') s ON s.chunk_schema = c.chunk_schema AND s.chunk_name = c.chunk_name
            WHERE c.hypertable_schema = 'public' AND c.hypertable_name = 'dhan_trade_packets'
            ORDER BY c.range_start DESC
            LIMIT 31
            """;
        return await _db.Database.SqlQueryRaw<DhanTradesChunkSize>(sql).ToListAsync(cancellationToken);
    }
}
