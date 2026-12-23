using Microsoft.Data.SqlClient;

namespace Schemorph.Provider.SqlServer;

/// <summary>
/// How long the statements that do the work may run: as long as they take, unless the connection string says
/// <c>Command Timeout</c>. The client's own defaults — 30 seconds in SqlClient, 60 in DacFx — are for an application's
/// queries; a data migration takes longer, and giving up on it part-way makes a re-run start over and stop at the same
/// place.
/// </summary>
/// <remarks>
/// Not for the comparison: it reads the catalog under DacFx's own 60 seconds per query, which neither its options nor
/// the connection string reach (measured, DacFx 170.6). Its publish runs an index build past the option as well.
/// </remarks>
internal static class SqlServerCommandTimeout
{
    private const string Keyword = "Command Timeout";

    /// <summary>The connection string for a connection that carries out a plan's statements.</summary>
    public static string ForWork(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (builder.ShouldSerialize(Keyword)) return connectionString;
        builder.CommandTimeout = 0;
        return builder.ConnectionString;
    }

    /// <summary>The same limit in seconds for a DacFx extract, which takes it as an option and does not read the connection string's. 0 is none.</summary>
    public static int Seconds(string connectionString) => new SqlConnectionStringBuilder(ForWork(connectionString)).CommandTimeout;
}
