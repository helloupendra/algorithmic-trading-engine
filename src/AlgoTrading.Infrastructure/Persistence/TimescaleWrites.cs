using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace AlgoTrading.Infrastructure.Persistence;

/// <summary>
/// Writes into a TimescaleDB hypertable whose older chunks are compressed.
/// </summary>
/// <remarks>
/// A backfill lands in weeks the compression policy has already packed. An
/// <c>INSERT ... ON CONFLICT</c> there has to unpack the matching rows to check
/// the key, and TimescaleDB stops any one statement's transaction at 100,000
/// unpacked rows (SQLSTATE 53400, "tuple decompression limit exceeded"). On
/// 7 Dec 2026 that failed every window of a gap import into 16–25 Nov. The limit
/// is lifted for that one transaction only (<c>SET LOCAL</c>), so nothing else on
/// the connection pool sees it; the compression policy packs the chunk again later.
/// </remarks>
public static class TimescaleWrites
{
    internal const string LiftDecompressionLimit =
        "SET LOCAL timescaledb.max_tuples_decompressed_per_dml_transaction = 0";

    /// <summary>
    /// Runs <paramref name="sql"/> in a transaction of its own, or in the one already
    /// open, with the decompression limit lifted. Returns the rows it affected.
    /// </summary>
    public static async Task<int> ExecuteIntoCompressedAsync(
        this DatabaseFacade database, string sql, object[] parameters, CancellationToken cancellationToken)
    {
        if (database.CurrentTransaction is not null)
        {
            await database.ExecuteSqlRawAsync(LiftDecompressionLimit, cancellationToken);
            return await database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
        }

        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await database.ExecuteSqlRawAsync(LiftDecompressionLimit, cancellationToken);
        int affected = await database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return affected;
    }
}
