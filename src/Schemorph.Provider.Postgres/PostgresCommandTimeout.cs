using System.Data.Common;
using Npgsql;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// How long the statements that do the work may run: as long as they take, unless the connection string says
/// <c>Command Timeout</c>. Npgsql's default of 30 seconds is for an application's queries; a data migration, a table
/// rewrite or a wait for a lock takes longer, and the client giving up on it rolls the whole apply back with an error
/// that names no reason. What bounds a wait is <c>--lock-timeout</c>, or the server's <c>statement_timeout</c>.
/// </summary>
/// <remarks>
/// Only for the connection that carries out the plan. The ledger's set-up and the catalog reads on connections of
/// their own keep the default: one of them waiting on a lock this process itself holds ends only by its timeout.
/// </remarks>
internal static class PostgresCommandTimeout
{
    /// <summary>The connection string for a connection that carries out a plan's statements.</summary>
    public static string ForWork(string connectionString)
    {
        // Read as written: Npgsql's own builder answers ContainsKey for every keyword it knows, given or not.
        var written = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (written.ContainsKey("Command Timeout") || written.ContainsKey("CommandTimeout")) return connectionString;
        return new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = 0 }.ConnectionString;
    }
}
