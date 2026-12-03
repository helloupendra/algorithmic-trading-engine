using System.Globalization;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// One gateway call's database work: a READ ONLY transaction whose every statement PostgreSQL stops after the
/// gateway's statement timeout.
/// </summary>
/// <remarks>
/// <para>
/// Read-only is enforced by the database, not by care: a write anywhere on the call's path, now or after a later
/// change, fails with SQLSTATE 25006 instead of happening. The timeout is <c>SET LOCAL</c>, so it ends with the
/// transaction and never leaks to the next user of the pooled connection. EF's command timeout is set a little past it,
/// a backstop should the server not answer the cancel.
/// </para>
/// <para>
/// The unit tests run on EF's in-memory store, which has no transactions: there the scope does nothing, and the
/// PostgreSQL integration tests prove the real one.
/// </para>
/// </remarks>
public sealed class DataGatewayReadScope : IAsyncDisposable
{
    private readonly IDbContextTransaction? _transaction;

    private DataGatewayReadScope(IDbContextTransaction? transaction) => _transaction = transaction;

    public static async Task<DataGatewayReadScope> BeginAsync(TradingDbContext db, int statementTimeoutMs, CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational()) return new DataGatewayReadScope(null);

        int timeout = Math.Max(100, statementTimeoutMs);
        db.Database.SetCommandTimeout(TimeSpan.FromMilliseconds(timeout) + TimeSpan.FromSeconds(2));
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // SET TRANSACTION must come before the transaction's first query; both statements go in one round trip.
            string sql = string.Create(CultureInfo.InvariantCulture, $"SET TRANSACTION READ ONLY; SET LOCAL statement_timeout = {timeout}");
            await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
            return new DataGatewayReadScope(transaction);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is PostgreSQL stopping a statement at the timeout (SQLSTATE 57014), or the
    /// client giving up on it.
    /// </summary>
    public static bool IsTimeout(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled }) return true;
            if (e is NpgsqlException { InnerException: TimeoutException }) return true;
        }

        return false;
    }

    /// <summary>The transaction is never committed: there is nothing to keep, and disposing it rolls it back.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_transaction is not null) await _transaction.DisposeAsync();
    }
}
