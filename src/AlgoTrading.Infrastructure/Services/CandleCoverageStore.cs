using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Infrastructure.Services;

/// <summary>
/// The counter's database work (see <see cref="CandleCoveragePlan"/>), and the read the
/// coverage endpoint makes. Every candle query is a range of one index: the primary
/// key for what is new, or one pair's slice of the unique (Symbol, Resolution,
/// TimeStampUtc) index. The candles table is a plain table, not a compressed
/// hypertable, so the TimescaleDB 2.28 DISTINCT-on-varchar fault cannot arise; the
/// pairs are cast to text all the same, as OptionContractBarWriter does.
/// </summary>
/// <remarks>
/// Every write is idempotent (a recount replaces the pair's row), so two API processes
/// overlapping for a minute during a deploy count the same pairs twice and nothing worse.
/// </remarks>
public sealed class CandleCoverageStore(TradingDbContext db)
{
    /// <summary>
    /// The inventory: every counted pair, or null while no full count has finished, when
    /// a missing pair would read as a pair with no candles.
    /// </summary>
    public static async Task<List<CandleCoverage>?> ReadAsync(TradingDbContext db, CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(db, cancellationToken)) return null;
        return await db.CandleCoverage.AsNoTracking().ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Whether candle_coverage can be read as the whole inventory: a full count has
    /// finished. Before that, a pair not counted yet would read as a pair with no candles.
    /// </summary>
    public static async Task<bool> IsReadyAsync(TradingDbContext db, CancellationToken cancellationToken)
    {
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == CandleCoverageState.SettingKey, cancellationToken);
        return CandleCoverageState.Read(setting?.Value).Ready;
    }

    public async Task<CandleCoverageState> LoadStateAsync(CancellationToken cancellationToken)
    {
        var row = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == CandleCoverageState.SettingKey, cancellationToken);
        return CandleCoverageState.Read(row?.Value);
    }

    public async Task SaveStateAsync(CandleCoverageState state, CancellationToken cancellationToken)
    {
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == CandleCoverageState.SettingKey, cancellationToken);
        if (row is null)
        {
            row = new SystemSetting { Key = CandleCoverageState.SettingKey };
            db.SystemSettings.Add(row);
        }

        row.Value = state.Write();
        row.Reason = "the candle coverage counter's place";
        row.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    /// <summary>The highest candle Id stored, 0 for an empty table: the end of the primary key.</summary>
    public async Task<long> MaxIdAsync(CancellationToken cancellationToken) =>
        await db.Candles.MaxAsync(c => (long?)c.Id, cancellationToken) ?? 0;

    /// <summary>Whether the candles table is small enough to count at any hour (<see cref="CandleCoveragePlan.SmallTableBytes"/>).</summary>
    public async Task<bool> IsSmallAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql()) return true;
        long bytes = await db.Database.SqlQuery<long>($"""SELECT pg_relation_size('candles') AS "Value" """).SingleAsync(cancellationToken);
        return bytes < CandleCoveragePlan.SmallTableBytes;
    }

    /// <summary>The pairs of the candles whose Id is in (<paramref name="afterId"/>, <paramref name="throughId"/>]: a range of the primary key.</summary>
    public async Task<List<CandlePair>> ChangedPairsAsync(long afterId, long throughId, CancellationToken cancellationToken)
    {
        if (throughId <= afterId) return [];

        if (!db.Database.IsNpgsql())
        {
            // The in-memory provider the unit tests use.
            return (await db.Candles.AsNoTracking()
                    .Where(c => c.Id > afterId && c.Id <= throughId)
                    .Select(c => new { c.Symbol, c.Resolution })
                    .Distinct()
                    .ToListAsync(cancellationToken))
                .Select(p => new CandlePair(p.Symbol, p.Resolution))
                .ToList();
        }

        var rows = await db.Database.SqlQuery<PairRow>($"""
            SELECT DISTINCT "Symbol"::text AS "Symbol", "Resolution"::text AS "Resolution"
            FROM candles
            WHERE "Id" > {afterId} AND "Id" <= {throughId}
            """).ToListAsync(cancellationToken);
        return rows.Select(r => new CandlePair(r.Symbol, r.Resolution)).ToList();
    }

    /// <summary>
    /// The next <paramref name="take"/> pairs after <paramref name="after"/> (from the first when null), in the
    /// unique index's order: a skip scan, one probe of the index per pair, never a read of the candles between.
    /// </summary>
    public async Task<List<CandlePair>> PairsAfterAsync(CandlePair? after, int take, CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql())
        {
            var all = (await db.Candles.AsNoTracking()
                    .Select(c => new { c.Symbol, c.Resolution })
                    .Distinct()
                    .ToListAsync(cancellationToken))
                .Select(p => new CandlePair(p.Symbol, p.Resolution))
                .OrderBy(p => p.Symbol, StringComparer.Ordinal)
                .ThenBy(p => p.Resolution, StringComparer.Ordinal);
            return all
                .Where(p => after is not { } a
                    || string.CompareOrdinal(p.Symbol, a.Symbol) > 0
                    || (p.Symbol == a.Symbol && string.CompareOrdinal(p.Resolution, a.Resolution) > 0))
                .Take(take)
                .ToList();
        }

        // The first pair of the batch is the anchor; each next one is the first index entry
        // past the pair before it. PostgreSQL evaluates the recursion only as far as LIMIT reads.
        var rows = after is { } a2
            ? await db.Database.SqlQuery<PairRow>($"""
                WITH RECURSIVE pairs AS (
                    (SELECT "Symbol", "Resolution" FROM candles
                     WHERE ("Symbol", "Resolution") > ({a2.Symbol}, {a2.Resolution})
                     ORDER BY "Symbol", "Resolution" LIMIT 1)
                    UNION ALL
                    SELECT n."Symbol", n."Resolution" FROM pairs p
                    CROSS JOIN LATERAL (
                        SELECT c."Symbol", c."Resolution" FROM candles c
                        WHERE (c."Symbol", c."Resolution") > (p."Symbol", p."Resolution")
                        ORDER BY c."Symbol", c."Resolution" LIMIT 1) n
                )
                SELECT "Symbol"::text AS "Symbol", "Resolution"::text AS "Resolution" FROM pairs LIMIT {take}
                """).ToListAsync(cancellationToken)
            : await db.Database.SqlQuery<PairRow>($"""
                WITH RECURSIVE pairs AS (
                    (SELECT "Symbol", "Resolution" FROM candles
                     ORDER BY "Symbol", "Resolution" LIMIT 1)
                    UNION ALL
                    SELECT n."Symbol", n."Resolution" FROM pairs p
                    CROSS JOIN LATERAL (
                        SELECT c."Symbol", c."Resolution" FROM candles c
                        WHERE (c."Symbol", c."Resolution") > (p."Symbol", p."Resolution")
                        ORDER BY c."Symbol", c."Resolution" LIMIT 1) n
                )
                SELECT "Symbol"::text AS "Symbol", "Resolution"::text AS "Resolution" FROM pairs LIMIT {take}
                """).ToListAsync(cancellationToken);
        return rows.Select(r => new CandlePair(r.Symbol, r.Resolution)).ToList();
    }

    /// <summary>
    /// Counts one pair on its slice of the unique index and replaces its row; a pair
    /// with no candles left loses its row. Returns the candles counted.
    /// </summary>
    public async Task<long> RecountAsync(CandlePair pair, DateTime nowUtc, CancellationToken cancellationToken)
    {
        nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        if (!db.Database.IsNpgsql())
        {
            var slice = db.Candles.AsNoTracking().Where(c => c.Symbol == pair.Symbol && c.Resolution == pair.Resolution);
            long n = await slice.LongCountAsync(cancellationToken);
            var row = await db.CandleCoverage.FirstOrDefaultAsync(c => c.Symbol == pair.Symbol && c.Resolution == pair.Resolution, cancellationToken);
            if (n == 0)
            {
                if (row is not null) db.CandleCoverage.Remove(row);
            }
            else
            {
                if (row is null)
                {
                    row = new CandleCoverage { Symbol = pair.Symbol, Resolution = pair.Resolution };
                    db.CandleCoverage.Add(row);
                }

                row.FirstUtc = await slice.MinAsync(c => c.TimeStampUtc, cancellationToken);
                row.LastUtc = await slice.MaxAsync(c => c.TimeStampUtc, cancellationToken);
                row.BarCount = n;
                row.CountedUtc = nowUtc;
            }

            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return n;
        }

        var count = await db.Database.SqlQuery<CountRow>($"""
            SELECT count(*) AS "Count", min("TimeStampUtc") AS "FirstUtc", max("TimeStampUtc") AS "LastUtc"
            FROM candles
            WHERE "Symbol" = {pair.Symbol} AND "Resolution" = {pair.Resolution}
            """).SingleAsync(cancellationToken);

        if (count.Count == 0 || count.FirstUtc is not { } first || count.LastUtc is not { } last)
        {
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM candle_coverage WHERE "Symbol" = {pair.Symbol} AND "Resolution" = {pair.Resolution}
                """, cancellationToken);
            return 0;
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO candle_coverage ("Symbol", "Resolution", "FirstUtc", "LastUtc", "BarCount", "CountedUtc")
            VALUES ({pair.Symbol}, {pair.Resolution}, {first}, {last}, {count.Count}, {nowUtc})
            ON CONFLICT ("Symbol", "Resolution") DO UPDATE SET
                "FirstUtc" = EXCLUDED."FirstUtc", "LastUtc" = EXCLUDED."LastUtc",
                "BarCount" = EXCLUDED."BarCount", "CountedUtc" = EXCLUDED."CountedUtc"
            """, cancellationToken);
        return count.Count;
    }

    /// <summary>
    /// After a full count: removes the rows not counted since it began, the pairs whose
    /// candles have all gone. A pair that is still stored was counted by the full count
    /// or, if new since it passed, by a minute's look. Returns the rows removed.
    /// </summary>
    public async Task<int> RemoveUncountedAsync(DateTime sinceUtc, CancellationToken cancellationToken)
    {
        sinceUtc = DateTime.SpecifyKind(sinceUtc, DateTimeKind.Utc);
        if (!db.Database.IsNpgsql())
        {
            var gone = await db.CandleCoverage.Where(c => c.CountedUtc < sinceUtc).ToListAsync(cancellationToken);
            db.CandleCoverage.RemoveRange(gone);
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return gone.Count;
        }

        return await db.Database.ExecuteSqlAsync($"""DELETE FROM candle_coverage WHERE "CountedUtc" < {sinceUtc}""", cancellationToken);
    }

    public sealed class PairRow
    {
        public string Symbol { get; set; } = string.Empty;
        public string Resolution { get; set; } = string.Empty;
    }

    public sealed class CountRow
    {
        public long Count { get; set; }
        public DateTime? FirstUtc { get; set; }
        public DateTime? LastUtc { get; set; }
    }
}
