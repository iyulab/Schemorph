using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.SqlServer;

/// <summary>
/// The query that counts the rows a declared CHECK or FOREIGN KEY would refuse, written from its declaration.
/// </summary>
internal static class RowRules
{
    /// <param name="column">The column an inline constraint is written on; null for a table constraint.</param>
    /// <param name="keyOf">The primary key columns the files declare for a table, for a reference that names none.</param>
    public static RowRule Of(
        string schema, string table, ConstraintDefinition constraint, string? column,
        Func<SchemaObjectName, IReadOnlyList<string>?> keyOf)
    {
        var name = constraint.ConstraintIdentifier?.Value;
        var target = $"{Quote(schema)}.{Quote(table)}";
        if (constraint is CheckConstraintDefinition check)
        {
            // UNKNOWN satisfies a CHECK, and NOT (UNKNOWN) does not select the row.
            return new RowRule($"{schema}.{table}", name, RowRuleKind.Check,
                $"SELECT COUNT_BIG(*) FROM {target} WHERE NOT ({TextOf(check.CheckCondition)}\n)");
        }

        var key = (ForeignKeyConstraintDefinition)constraint;
        var columns = key.Columns.Count > 0 ? key.Columns.Select(c => c.Value).ToList() : column is null ? [] : [column];
        var referenced = key.ReferencedTableColumns.Count > 0
            ? key.ReferencedTableColumns.Select(c => c.Value).ToList()
            : keyOf(key.ReferenceTableName);
        if (referenced is null || referenced.Count != columns.Count || columns.Count == 0)
        {
            return new RowRule($"{schema}.{table}", name, RowRuleKind.ForeignKey, null,
                "The key names no referenced columns, and the files do not declare the primary key it refers to.");
        }

        var parent = $"{Quote(key.ReferenceTableName.SchemaIdentifier?.Value ?? "dbo")}.{Quote(key.ReferenceTableName.BaseIdentifier.Value)}";
        var given = string.Join(" AND ", columns.Select(c => $"c.{Quote(c)} IS NOT NULL"));
        var match = string.Join(" AND ", columns.Zip(referenced, (c, p) => $"p.{Quote(p)} = c.{Quote(c)}"));
        return new RowRule($"{schema}.{table}", name, RowRuleKind.ForeignKey,
            $"SELECT COUNT_BIG(*) FROM {target} AS c WHERE {given} AND NOT EXISTS (SELECT 1 FROM {parent} AS p WHERE {match})");
    }

    public static async Task<IReadOnlyList<RowCheck>> CountAsync(
        string connectionString, IReadOnlyList<RowRule> rules, CancellationToken cancellationToken)
    {
        var counted = new List<RowCheck>();
        await using var connection = new SqlConnection(SqlServerCommandTimeout.ForWork(connectionString));
        await connection.OpenAsync(cancellationToken);
        foreach (var rule in rules)
        {
            var (violations, reason) = ((long?)null, rule.Reason);
            if (rule.CountSql is not null)
            {
                try
                {
                    await using var command = new SqlCommand(rule.CountSql, connection);
                    violations = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
                }
                // An error of the query. One that ends the connection is not about this rule.
                catch (SqlException ex) when (connection.State == System.Data.ConnectionState.Open && !cancellationToken.IsCancellationRequested)
                {
                    reason = $"Msg {ex.Number}: {ex.Message}";
                }
            }
            counted.Add(new RowCheck(rule.ObjectName, rule.Constraint, rule.Kind, violations, rule.CountSql, reason));
        }
        return counted;
    }

    private static string TextOf(TSqlFragment fragment) => string.Concat(
        Enumerable.Range(fragment.FirstTokenIndex, fragment.LastTokenIndex - fragment.FirstTokenIndex + 1)
            .Select(i => fragment.ScriptTokenStream[i].Text));

    private static string Quote(string name) => $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]";
}
