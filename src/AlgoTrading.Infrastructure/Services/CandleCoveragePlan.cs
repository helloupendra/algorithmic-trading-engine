using System.Text.Json;

namespace AlgoTrading.Infrastructure.Services;

// The stored-history inventory (GET api/MarketData/coverage) reads candle_coverage,
// one row per (symbol, resolution), instead of grouping every candle per request:
// on 12 Dec 2026 that GROUP BY over about 95 million rows passed the 30-second
// command timeout (incident #623). The rows are kept two ways:
//
//  1. Every minute, the candles added since the last look are found by their Id
//     (the primary key only grows), and each (symbol, resolution) they belong to
//     is counted again on its slice of the unique index: about 0.2 s for five years
//     of one stock's minutes. Any writer is seen this way, the API's own and the
//     Python importers alike, without a trigger or a change to any of them.
//  2. Once a night, and the first time, every pair is counted again, a few at a
//     time. That catches what an Id cannot show: a deleted candle, and a transaction
//     that took its Ids before one look and committed after the next.
//
// The full count reads the whole unique index (about 9 GB on the desk), so it runs
// only at quiet hours: from 01:00 to 08:30 IST, or at the weekend. The minute's
// look reads only what is new, so it runs at any hour.

/// <summary>Where the counter has got to, kept in system_settings so a restart resumes.</summary>
public sealed class CandleCoverageState
{
    public const string SettingKey = "coverage.candles.state";

    /// <summary>The highest candle Id the minute's look has read up to; null until the first full count begins.</summary>
    public long? ScannedThroughId { get; set; }

    /// <summary>The next look reads from here: one look behind <see cref="ScannedThroughId"/>, so every Id is read twice.</summary>
    public long? RescanFromId { get; set; }

    /// <summary>When a minute's look last moved the place on (read Ids it had not read twice yet).</summary>
    public DateTime? LastReadUtc { get; set; }

    /// <summary>When the full count in progress began; null when none is.</summary>
    public DateTime? PassStartedUtc { get; set; }

    /// <summary>The last pair the full count in progress has counted; the next batch starts after it.</summary>
    public string? PassAfterSymbol { get; set; }

    public string? PassAfterResolution { get; set; }

    /// <summary>Pairs and candles the full count in progress has counted so far.</summary>
    public long PassPairs { get; set; }

    public long PassCandles { get; set; }

    /// <summary>When the last finished full count began and ended.</summary>
    public DateTime? LastPassStartedUtc { get; set; }

    public DateTime? LastPassCompletedUtc { get; set; }

    /// <summary>What the last finished full count found.</summary>
    public long LastPassPairs { get; set; }

    public long LastPassCandles { get; set; }

    /// <summary>
    /// Whether candle_coverage can be read as the whole inventory: true once a full
    /// count has finished. Before that, a pair not counted yet would read as a pair
    /// with no candles.
    /// </summary>
    public bool Ready => LastPassCompletedUtc is not null;

    public static CandleCoverageState Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new CandleCoverageState();
        try
        {
            return JsonSerializer.Deserialize<CandleCoverageState>(json) ?? new CandleCoverageState();
        }
        catch (JsonException)
        {
            return new CandleCoverageState();
        }
    }

    public string Write() => JsonSerializer.Serialize(this);
}

/// <summary>One (symbol, resolution) of the candles table.</summary>
public readonly record struct CandlePair(string Symbol, string Resolution);

/// <summary>
/// The Ids one look reads, (<see cref="AfterId"/>, <see cref="ThroughId"/>], and the
/// state it leaves behind.
/// </summary>
public readonly record struct CandleIdRange(long AfterId, long ThroughId, long NextRescanFromId, long NextScannedThroughId)
{
    public bool IsEmpty => ThroughId <= AfterId;
}

/// <summary>The counter's rules, without a database: which Ids to read, and when the full count may run.</summary>
public static class CandleCoveragePlan
{
    /// <summary>The nightly full count is due from this IST time.</summary>
    public static readonly TimeOnly RecountAtIst = new(2, 30);

    /// <summary>On a weekday a full count runs only from <see cref="QuietFromIst"/> to <see cref="QuietUntilIst"/> IST.</summary>
    /// <remarks>
    /// After the nightly candle archive (23:50, or 00:15 while the US is on standard
    /// time) and the checks that follow it, and well before the 09:00 MCX open.
    /// </remarks>
    public static readonly TimeOnly QuietFromIst = new(1, 0);

    public static readonly TimeOnly QuietUntilIst = new(8, 30);

    /// <summary>A candles table smaller than this is counted at any hour: a new install, a test database.</summary>
    public const long SmallTableBytes = 256L * 1024 * 1024;

    /// <summary>At most this many Ids are read in one look; a bigger import is read over the next looks.</summary>
    public const long IdsPerLook = 1_000_000;

    /// <summary>Pairs counted between two saves of the full count's place.</summary>
    public const int PairsPerBatch = 25;

    /// <summary>A full count stops for the minute after this long and goes on at the next, so it never runs flat out.</summary>
    public static readonly TimeSpan PassSlice = TimeSpan.FromSeconds(30);

    /// <summary>Whether <paramref name="nowUtc"/> is a quiet hour: the weekend, or a weekday from 01:00 to 08:30 IST.</summary>
    public static bool Quiet(DateTime nowUtc)
    {
        var ist = IstTime.ToIst(nowUtc);
        if (ist.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return true;
        var time = TimeOnly.FromDateTime(ist);
        return time >= QuietFromIst && time < QuietUntilIst;
    }

    /// <summary>The latest <see cref="RecountAtIst"/> at or before <paramref name="nowUtc"/>, as UTC.</summary>
    public static DateTime LatestRecountUtc(DateTime nowUtc)
    {
        var today = IstTime.DateOf(nowUtc);
        var at = IstTime.FromIst(today.ToDateTime(RecountAtIst));
        return at <= nowUtc ? at : IstTime.FromIst(today.AddDays(-1).ToDateTime(RecountAtIst));
    }

    /// <summary>
    /// Whether a full count should be running: one is in progress, none has ever
    /// finished, or none has begun since the latest <see cref="RecountAtIst"/>.
    /// </summary>
    public static bool PassDue(CandleCoverageState state, DateTime nowUtc) =>
        state.PassStartedUtc is not null
        || state.LastPassCompletedUtc is null
        || state.LastPassStartedUtc is null
        || state.LastPassStartedUtc < LatestRecountUtc(nowUtc);

    /// <summary>Whether a full count may read now: at a quiet hour, or at any hour on a small table.</summary>
    public static bool MayCountAll(DateTime nowUtc, bool smallTable) => smallTable || Quiet(nowUtc);

    /// <summary>
    /// The Ids the next look reads, given the highest Id stored now. Null before the
    /// first full count has set the starting point.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A look reads from <see cref="CandleCoverageState.RescanFromId"/>, the end of the
    /// look before last, so every Id is read by two looks a minute apart: a writer
    /// that took its Ids just before one look and committed just after it is still
    /// seen. Recounting a pair is exact, so reading an Id twice counts nothing twice.
    /// </para>
    /// <para>
    /// More than <paramref name="idsPerLook"/> new Ids (a big import) are read a slice
    /// a look, oldest first, and a slice below the newest Id is not read again. When
    /// the highest Id is below what was read (the newest candles deleted, a test table
    /// emptied), the starting point comes down to it, so the next candles are seen.
    /// </para>
    /// </remarks>
    public static CandleIdRange? NextRange(CandleCoverageState state, long maxId, long idsPerLook = IdsPerLook)
    {
        if (state.ScannedThroughId is not { } through) return null;
        long from = Math.Min(state.RescanFromId ?? through, through);
        if (maxId < through)
        {
            through = maxId;
            from = Math.Min(from, maxId);
        }

        long to = Math.Min(maxId, from + Math.Max(1, idsPerLook));
        long nextRescan = to < maxId ? to : Math.Min(through, to);
        return new CandleIdRange(from, to, nextRescan, to);
    }
}
