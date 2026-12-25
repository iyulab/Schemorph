using Npgsql;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// One apply at a time per target schema: an advisory lock on a connection of its own. It belongs to that
/// connection's transaction rather than to its session, so it is released with it even where a pooler in front of
/// the server hands the server session to someone else. The transaction is idle for the whole apply and must hold no
/// snapshot while it is: one would keep every row version since alive, and every concurrent index build waiting -
/// the online stage of the very apply that has the lock among them.
/// </summary>
internal sealed class PostgresApplyLock(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    public static async Task<IAsyncDisposable> AcquireAsync(
        string connectionString, TimeSpan? timeout, Action? onWaiting, CancellationToken cancellationToken)
    {
        var schema = PostgresProvider.TargetSchemaOf(connectionString);
        var connection = new NpgsqlConnection(connectionString);
        NpgsqlTransaction? transaction = null;
        try
        {
            await connection.OpenAsync(cancellationToken);
            transaction = await connection.BeginTransactionAsync(cancellationToken);
            // An apply takes as long as it takes, and this transaction is idle for all of it: the server's own limits on
            // that (transaction_timeout exists from PostgreSQL 17) would end it, and the lock with it.
            await using (var limits = new NpgsqlCommand(
                "SELECT set_config(name, '0', true) FROM pg_settings WHERE name IN ('idle_in_transaction_session_timeout', 'transaction_timeout')",
                connection, transaction))
            {
                await limits.ExecuteNonQueryAsync(cancellationToken);
            }
            // The SET is there to end the SELECT: the server keeps the snapshot of a query until the next statement
            // replaces it, and SET takes none of its own.
            await using var request = new NpgsqlCommand(
                "SELECT pg_try_advisory_xact_lock(hashtextextended(@key, 0)); SET LOCAL idle_in_transaction_session_timeout = 0",
                connection, transaction);
            request.Parameters.AddWithValue("key", $"schemorph apply {schema}");
            await ApplyLock.WaitAsync(
                async ct => (bool)(await request.ExecuteScalarAsync(ct))!, timeout, onWaiting, cancellationToken);
            return new PostgresApplyLock(connection, transaction);
        }
        catch
        {
            if (transaction is not null) await ReleaseAsync(transaction);
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseAsync(transaction);
        await connection.DisposeAsync();
    }

    // A connection that is already gone has released the lock; there is nothing left to report.
    private static async Task ReleaseAsync(NpgsqlTransaction transaction)
    {
        try { await transaction.DisposeAsync(); }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or IOException) { }
    }
}
