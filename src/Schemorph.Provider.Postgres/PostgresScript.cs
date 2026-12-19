using System.Text;
using Npgsql;
using PgSqlParser;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// Runs SQL text of any number of statements. Given the text whole, the driver cuts it at each semicolon outside quotes,
/// which is inside the statement when a routine has a <c>BEGIN ATOMIC … END</c> body; so the statements are told apart by
/// the engine's own grammar and handed over one by one.
/// </summary>
internal static class PostgresScript
{
    public static async Task ExecuteAsync(
        string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var statements = Statements(sql);
        if (statements.Count == 0)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var statement in statements) batch.BatchCommands.Add(new NpgsqlBatchCommand(statement));
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The statements of <paramref name="sql"/>; empty when the parser cannot read it, which is the engine's to answer.</summary>
    internal static IReadOnlyList<string> Statements(string sql)
    {
        var parsed = Parser.Parse(sql);
        if (parsed.Error is not null || parsed.Value is null) return [];

        var bytes = Encoding.UTF8.GetBytes(sql);   // the parser counts bytes
        return [.. parsed.Value.Stmts.Select(s => Encoding.UTF8.GetString(
            bytes, s.StmtLocation, s.StmtLen == 0 ? bytes.Length - s.StmtLocation : s.StmtLen).Trim())];
    }
}
