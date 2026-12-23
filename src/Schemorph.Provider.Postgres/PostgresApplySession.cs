using Npgsql;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// The PG half of ADR-0004's declared apply-unit transaction: one connection,
/// one transaction, held open across every execution call the apply makes.
/// Internal — <see cref="IApplySession"/> is all the core ever sees; only this
/// project reaches for <see cref="Connection"/>/<see cref="Transaction"/> to
/// hand the SAME boundary to <see cref="PostgresScriptExecutor"/> and
/// <see cref="PostgresLedgerStore"/>.
/// </summary>
internal sealed class PostgresApplySession : IApplySession
{
    private bool _completed;

    private PostgresApplySession(NpgsqlConnection connection, NpgsqlTransaction transaction, string connectionString)
    {
        Connection = connection;
        Transaction = transaction;
        ConnectionString = connectionString;
    }

    public NpgsqlConnection Connection { get; }
    public NpgsqlTransaction Transaction { get; }

    /// <summary>
    /// The string this session was opened with, kept alongside the connection
    /// rather than read back off <see cref="Connection"/> — Npgsql is not
    /// guaranteed to echo it verbatim, and <c>TargetSchemaOf</c> needs exactly
    /// what was given.
    /// </summary>
    public string ConnectionString { get; }

    public static async Task<PostgresApplySession> OpenAsync(
        string connectionString, ApplySessionOptions? options, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(PostgresCommandTimeout.ForWork(connectionString));
        await connection.OpenAsync(cancellationToken);
        var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var session = new PostgresApplySession(connection, transaction, connectionString);
        if (options?.LockTimeout is { } timeout)
        {
            try
            {
                // SET LOCAL's parameterizable form: is_local = true scopes the setting to this
                // transaction, so it ends with the commit or rollback and never leaks into the pool.
                // Milliseconds with an explicit unit — the server's own default unit, spelled out.
                await using var command = new NpgsqlCommand("SELECT set_config('lock_timeout', @value, true)", connection, transaction);
                command.Parameters.AddWithValue("value", $"{(long)timeout.TotalMilliseconds}ms");
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch
            {
                await session.DisposeAsync();
                throw;
            }
        }
        return session;
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        await Transaction.CommitAsync(cancellationToken);
        _completed = true;
    }

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        await Transaction.RollbackAsync(cancellationToken);
        _completed = true;
    }

    /// <summary>
    /// Rolls back if neither <see cref="CommitAsync"/> nor
    /// <see cref="RollbackAsync"/> ran first (e.g. a plan-hash mismatch, which
    /// aborts before anything executes) — standard ADO.NET transaction
    /// disposal semantics, made explicit here rather than left implicit. The
    /// implicit rollback is best-effort: a broken connection can make it throw,
    /// and disposing the transaction and the connection below must still run
    /// regardless — a connection leaked out of the pool here is worse than an
    /// already-dead transaction failing to roll back cleanly.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!_completed)
        {
            try { await Transaction.RollbackAsync(); }
            catch { /* best-effort — the transaction may already be dead; disposal below must still run */ }
        }
        await Transaction.DisposeAsync();
        await Connection.DisposeAsync();
    }

    /// <summary>Downcast with a real error — mirrors <see cref="PostgresDesiredState.From"/>: only this provider's own session ever reaches its own execution calls.</summary>
    public static PostgresApplySession From(IApplySession session) => session as PostgresApplySession
        ?? throw new ArgumentException(
            $"The apply session was not opened by this provider (got {session.GetType().Name}).", nameof(session));
}
