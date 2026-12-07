using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services.OptionHistory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// Writes <c>option_chain_minutes</c> from the recorded chain: the newest
/// captures as they land, a past day's missing minutes for the backfill, and
/// the minutes the recorder never captured from Dhan's option history.
/// </summary>
/// <remarks>
/// <para>
/// The first capture of a minute is the minute's row, and a row once written is
/// never rewritten: the live pass and the backfill both walk captures oldest
/// first and skip a minute already present, so they agree whichever runs, and a
/// restart or a second run of the backfill adds only what is missing.
/// </para>
/// <para>
/// Every read of <c>option_chain_snapshots</c> is a range on (Underlying,
/// ExpiryDate, CapturedUtc) or a short range on CapturedUtc: one capture's
/// strikes, a batch of a day's captures, or the last few minutes. Nothing scans.
/// MCX chains are left out: their options are written on a future, expire at a
/// different hour, and the recorder's spot for them is not that future.
/// </para>
/// </remarks>
public sealed class OptionChainMinuteWriter
{
    /// <summary>Captures read and priced together by the backfill.</summary>
    public const int BatchCaptures = 15;

    /// <summary>The nearest-expiry history series, as <see cref="IndexOptionHistory"/> reads it.</summary>
    private const string HistoryFlag = "WEEK";
    private const int HistoryCode = 1;
    private const string HistoryResolution = "1m";

    private readonly TradingDbContext _db;
    private readonly ILogger _logger;

    public OptionChainMinuteWriter(TradingDbContext db, ILogger<OptionChainMinuteWriter>? logger = null)
    {
        _db = db;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>One capture of one expiry: what to read.</summary>
    public readonly record struct CaptureKey(string Underlying, DateOnly ExpiryDate, DateTime CapturedUtc);

    /// <summary>Whether a chain's minutes are kept: everything but MCX.</summary>
    public static bool Kept(string underlying) => !UnderlyingCatalog.IsCommodity(underlying);

    // ------------------------------------------------------------------
    // Live
    // ------------------------------------------------------------------

    /// <summary>
    /// Prices every capture after <paramref name="sinceUtc"/> whose minute has
    /// no row yet, oldest first. Returns the rows written and the newest capture seen.
    /// </summary>
    public async Task<(int Written, DateTime? NewestUtc)> CatchUpAsync(DateTime sinceUtc, CancellationToken cancellationToken)
    {
        var since = DateTime.SpecifyKind(sinceUtc, DateTimeKind.Utc);
        var captures = await _db.OptionChainSnapshots.AsNoTracking()
            .Where(x => x.CapturedUtc > since)
            .GroupBy(x => new { x.Underlying, x.ExpiryDate, x.CapturedUtc })
            .Select(g => new { g.Key.Underlying, g.Key.ExpiryDate, g.Key.CapturedUtc })
            .ToListAsync(cancellationToken);
        if (captures.Count == 0) return (0, null);

        var newest = DateTime.SpecifyKind(captures.Max(c => c.CapturedUtc), DateTimeKind.Utc);
        var keys = captures
            .Where(c => Kept(c.Underlying))
            .Select(c => new CaptureKey(c.Underlying, c.ExpiryDate, DateTime.SpecifyKind(c.CapturedUtc, DateTimeKind.Utc)))
            .ToList();
        var fresh = await WithoutRowsAsync(keys, ChainMinuteCalculator.MinuteOf(since), cancellationToken);

        int written = 0;
        foreach (var capture in fresh)
        {
            var rows = await ReadCapturesAsync(capture.Underlying, capture.ExpiryDate, capture.CapturedUtc, capture.CapturedUtc, cancellationToken);
            written += await WriteAsync(rows.Select(ChainMinuteCalculator.Compute).ToList(), cancellationToken);
        }
        return (written, newest);
    }

    // ------------------------------------------------------------------
    // Backfill: a recorded day
    // ------------------------------------------------------------------

    /// <summary>
    /// The captures of one underlying on one IST day, per expiry, whose minute
    /// has no row yet, oldest first.
    /// </summary>
    public async Task<IReadOnlyList<CaptureKey>> MissingCapturesAsync(string underlying, DateOnly day, CancellationToken cancellationToken)
    {
        if (!Kept(underlying)) return Array.Empty<CaptureKey>();
        var fromUtc = IstTime.StartOfDayUtc(day);
        var untilUtc = IstTime.StartOfDayUtc(day.AddDays(1));

        // The day's expiries, a seek each: the next expiry from the day on with a
        // capture that day. The recorder never writes an expiry behind the day.
        var keys = new List<CaptureKey>();
        var rows = _db.OptionChainSnapshots.AsNoTracking().Where(x => x.Underlying == underlying);
        var from = day.AddDays(-7);
        for (int probe = 0; probe < 12; probe++)
        {
            var expiry = await rows.Where(x => x.ExpiryDate >= from).MinAsync(x => (DateOnly?)x.ExpiryDate, cancellationToken);
            if (expiry is not { } e) break;
            from = e.AddDays(1);

            var stamps = await rows
                .Where(x => x.ExpiryDate == e && x.CapturedUtc >= fromUtc && x.CapturedUtc < untilUtc)
                .Select(x => x.CapturedUtc)
                .Distinct()
                .ToListAsync(cancellationToken);
            keys.AddRange(stamps.Select(s => new CaptureKey(underlying, e, DateTime.SpecifyKind(s, DateTimeKind.Utc))));
            if (e > day.AddDays(120)) break;
        }

        return await WithoutRowsAsync(keys, fromUtc, cancellationToken);
    }

    /// <summary>Reads and prices a batch of one expiry's captures, and writes their rows.</summary>
    public async Task<int> WriteCapturesAsync(IReadOnlyList<CaptureKey> batch, CancellationToken cancellationToken)
    {
        int written = 0;
        foreach (var group in batch.GroupBy(k => (k.Underlying, k.ExpiryDate)))
        {
            var wanted = group.Select(k => k.CapturedUtc).ToHashSet();
            var captures = await ReadCapturesAsync(group.Key.Underlying, group.Key.ExpiryDate, wanted.Min(), wanted.Max(), cancellationToken);
            written += await WriteAsync(captures
                .Where(c => wanted.Contains(c.CapturedUtc))
                .Select(ChainMinuteCalculator.Compute)
                .ToList(), cancellationToken);
        }
        return written;
    }

    // ------------------------------------------------------------------
    // Backfill: minutes the recorder missed, from the option history
    // ------------------------------------------------------------------

    /// <summary>
    /// Fills the minutes of one session the recorder never captured for the
    /// nearest expiry, from Dhan's 1-minute history of the strikes around the
    /// money. A row from a bar is stamped at the bar's end, the moment its close
    /// and open interest describe. Returns the rows written.
    /// </summary>
    /// <param name="expiry">The nearest expiry on the day, from the exchange calendar.</param>
    public async Task<int> FillFromHistoryAsync(string underlying, DateOnly day, DateOnly expiry, CancellationToken cancellationToken)
    {
        var fromUtc = IstTime.StartOfDayUtc(day);
        var untilUtc = IstTime.StartOfDayUtc(day.AddDays(1));

        var have = (await _db.OptionChainMinutes.AsNoTracking()
                .Where(m => m.Underlying == underlying && m.ExpiryDate == expiry && m.MinuteUtc >= fromUtc && m.MinuteUtc < untilUtc)
                .Select(m => m.MinuteUtc)
                .ToListAsync(cancellationToken))
            .Select(m => DateTime.SpecifyKind(m, DateTimeKind.Utc))
            .ToHashSet();

        var bars = await _db.OptionHistoryBars.AsNoTracking()
            .Where(x => x.Underlying == underlying && x.ExpiryFlag == HistoryFlag && x.ExpiryCode == HistoryCode
                        && x.Resolution == HistoryResolution && x.BarStartUtc >= fromUtc && x.BarStartUtc < untilUtc)
            .Select(x => new { x.BarStartUtc, x.Strike, x.OptionType, x.Close, x.Volume, x.OpenInterest, x.ImpliedVolatility, x.SpotPrice })
            .ToListAsync(cancellationToken);
        if (bars.Count == 0) return 0;

        // Each contract's first open interest of the session is its baseline: the
        // history has no previous close.
        var baseline = bars
            .Where(b => b.OpenInterest is not null)
            .GroupBy(b => (b.Strike, b.OptionType))
            .ToDictionary(g => g.Key, g => g.MinBy(b => b.BarStartUtc)!.OpenInterest);

        // The session's bars only: from the open to the contract's close that day.
        var openUtc = IstTime.FromIst(day.ToDateTime(EquityMarketHours.Open));
        var closeUtc = expiry == day
            ? ExpiryClock.ExpiryUtc(day, UnderlyingCatalog.IsIndex(underlying))
            : IstTime.FromIst(day.ToDateTime(EquityMarketHours.DerivativesCloseOn(day)));

        var rows = new List<OptionChainMinute>();
        foreach (var minute in bars.GroupBy(b => b.BarStartUtc).OrderBy(g => g.Key))
        {
            var startUtc = DateTime.SpecifyKind(minute.Key, DateTimeKind.Utc);
            if (startUtc < openUtc || startUtc >= closeUtc) continue;
            var endUtc = startUtc.AddMinutes(1);
            if (have.Contains(endUtc)) continue;
            decimal spot = minute.Select(b => b.SpotPrice).FirstOrDefault(s => s is > 0) ?? 0m;
            if (spot <= 0) continue;

            var legs = minute.Select(b => new ChainMinuteCalculator.Leg(
                    b.Strike,
                    b.OptionType == "CE",
                    b.Close,
                    null,
                    null,
                    b.OpenInterest,
                    baseline.GetValueOrDefault((b.Strike, b.OptionType)),
                    b.Volume,
                    b.ImpliedVolatility))
                .ToList();
            rows.Add(ChainMinuteCalculator.Compute(new ChainMinuteCalculator.Capture(
                underlying, expiry, endUtc, spot, OptionChainMinute.HistorySource, legs, WholeChain: false)));
        }

        return await WriteAsync(rows, cancellationToken);
    }

    // ------------------------------------------------------------------
    // Shared
    // ------------------------------------------------------------------

    /// <summary>
    /// The captures whose minute has no row, the first of each minute only, oldest first.
    /// </summary>
    private async Task<List<CaptureKey>> WithoutRowsAsync(IReadOnlyCollection<CaptureKey> keys, DateTime fromMinuteUtc, CancellationToken cancellationToken)
    {
        if (keys.Count == 0) return new List<CaptureKey>();
        var underlyings = keys.Select(k => k.Underlying).Distinct().ToList();
        var until = keys.Max(k => k.CapturedUtc).AddMinutes(1);
        var existing = (await _db.OptionChainMinutes.AsNoTracking()
                .Where(m => underlyings.Contains(m.Underlying) && m.MinuteUtc >= fromMinuteUtc && m.MinuteUtc < until)
                .Select(m => new { m.Underlying, m.ExpiryDate, m.MinuteUtc })
                .ToListAsync(cancellationToken))
            .Select(m => (m.Underlying, m.ExpiryDate, DateTime.SpecifyKind(m.MinuteUtc, DateTimeKind.Utc)))
            .ToHashSet();

        var result = new List<CaptureKey>();
        foreach (var key in keys.OrderBy(k => k.CapturedUtc))
        {
            if (existing.Add((key.Underlying, key.ExpiryDate, ChainMinuteCalculator.MinuteOf(key.CapturedUtc))))
                result.Add(key);
        }
        return result;
    }

    /// <summary>One expiry's captures between two moments, each as a calculator input.</summary>
    private async Task<List<ChainMinuteCalculator.Capture>> ReadCapturesAsync(
        string underlying, DateOnly expiry, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken)
    {
        var rows = await _db.OptionChainSnapshots.AsNoTracking()
            .Where(x => x.Underlying == underlying && x.ExpiryDate == expiry && x.CapturedUtc >= fromUtc && x.CapturedUtc <= toUtc)
            .Select(x => new
            {
                x.CapturedUtc, x.SpotPrice, x.StrikePrice, x.OptionType, x.LastTradedPrice, x.BidPrice, x.AskPrice,
                x.OpenInterest, x.OpenInterestAtOpen, x.Volume, x.ImpliedVolatility, x.SourceKey,
            })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(r => r.CapturedUtc)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                string source = g.First().SourceKey;
                bool percent = OptionMath.ChainSourceStoresPercent(source);
                return new ChainMinuteCalculator.Capture(
                    underlying,
                    expiry,
                    DateTime.SpecifyKind(g.Key, DateTimeKind.Utc),
                    g.Max(r => r.SpotPrice),
                    string.IsNullOrWhiteSpace(source) ? "unknown" : source,
                    g.Select(r => new ChainMinuteCalculator.Leg(
                            r.StrikePrice,
                            string.Equals(r.OptionType, "CE", StringComparison.OrdinalIgnoreCase),
                            r.LastTradedPrice,
                            r.BidPrice,
                            r.AskPrice,
                            r.OpenInterest,
                            r.OpenInterestAtOpen,
                            r.Volume,
                            OptionMath.IvPercent(r.ImpliedVolatility, percent)))
                        .ToList());
            })
            .ToList();
    }

    /// <summary>
    /// Inserts rows, one statement per batch. A backfill lands in weeks the
    /// compression policy has packed, so the decompression limit is lifted for
    /// the transaction (<see cref="TimescaleWrites"/>). A key another writer took
    /// first is skipped, not thrown.
    /// </summary>
    public async Task<int> WriteAsync(IReadOnlyList<OptionChainMinute> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return 0;
        bool relational = _db.Database.IsRelational();
        try
        {
            if (relational)
            {
                await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
                await _db.Database.ExecuteSqlRawAsync(TimescaleWrites.LiftDecompressionLimit, cancellationToken);
                _db.OptionChainMinutes.AddRange(rows);
                await _db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                _db.OptionChainMinutes.AddRange(rows);
                await _db.SaveChangesAsync(cancellationToken);
            }
            return rows.Count;
        }
        catch (DbUpdateException ex)
        {
            // Another writer (a second API on the same database) got there
            // first. Its row is the same capture's, so nothing is lost.
            _logger.LogInformation(ex, "Chain minutes: {Count} rows for {Underlying} not written; a row for the minute already exists.",
                rows.Count, rows[0].Underlying);
            return 0;
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }
}
