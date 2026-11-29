using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Schemorph.Provider.SqlServer;

/// <summary>
/// Writes a desired computed column the way the live database already holds it, when the engine says the two are the
/// same column — so that comparing them finds nothing to change.
/// </summary>
/// <remarks>
/// <para>
/// SQL Server does not keep a computed column's expression as written: it stores its own spelling
/// (<c>CAST(x AS decimal(8,2))</c> becomes <c>(CONVERT([decimal](8,2),x))</c>, <c>YEAR(d)</c> becomes
/// <c>datepart(year,d)</c>), and it infers that a persisted column whose expression cannot be NULL is <c>NOT NULL</c>. The
/// comparison reads both differences as a changed column and re-creates it on every apply — recomputing the whole table
/// and rebuilding the column's indexes, for a schema that did not change.
/// </para>
/// <para>
/// The engine decides what is the same, not this class: each desired table that has a computed column the live table
/// also has is created once more as a temporary table in the same session, and the definition, persistence and
/// nullability the engine stores for it are read back. A desired column whose stored form equals the live column's is
/// written in that form; anything else is left as written, so a real change still reaches the comparison. When the
/// engine cannot be asked (no connection, a probe it refuses, a column carrying more than its expression), the desired
/// state is used as written — the comparison is then what it was before.
/// </para>
/// </remarks>
internal static class ComputedColumnAligner
{
    private const string ProbeTable = "#schemorph_computed_probe";

    /// <summary>A computed column as the engine stores it.</summary>
    internal sealed record Stored(string Definition, bool Persisted, bool Nullable);

    /// <summary>The desired batches, with every computed column the engine holds identically written as it holds it.</summary>
    internal static IReadOnlyList<string> Align(IReadOnlyList<string> batches, string connectionString, CancellationToken cancellationToken)
    {
        var declared = Declared(batches);
        if (declared.Count == 0) return batches;
        try
        {
            using var connection = new SqlConnection(connectionString);
            connection.Open();
            var live = ReadLive(connection, cancellationToken);
            if (live.Count == 0) return batches;
            return Rewrite(batches, declared, live, table => Probe(connection, table, cancellationToken));
        }
        catch (SqlException)
        {
            return batches;
        }
    }

    /// <summary>A desired <c>CREATE TABLE</c> with at least one computed column.</summary>
    internal sealed record DeclaredTable(int Batch, string Name, string ProbeScript, IReadOnlyList<ColumnDefinition> Computed);

    internal static List<DeclaredTable> Declared(IReadOnlyList<string> batches)
    {
        var tables = new List<DeclaredTable>();
        for (var i = 0; i < batches.Count; i++)
        {
            if (Parse(batches[i]) is not { } script) continue;
            foreach (var create in script.Batches.SelectMany(b => b.Statements).OfType<CreateTableStatement>())
            {
                var computed = create.Definition?.ColumnDefinitions.Where(c => c.ComputedColumnExpression is not null).ToList();
                if (computed is not { Count: > 0 }) continue;
                var name = create.SchemaObjectName;
                var text = batches[i].Substring(create.StartOffset, create.FragmentLength);
                var nameStart = name.StartOffset - create.StartOffset;
                var probe = text[..nameStart] + ProbeTable + text[(nameStart + name.FragmentLength)..];
                tables.Add(new DeclaredTable(i, $"{name.SchemaIdentifier?.Value ?? "dbo"}.{name.BaseIdentifier.Value}", probe, computed));
            }
        }
        return tables;
    }

    /// <summary>
    /// Writes each computed column whose probed form equals the live one in that form. A column that carries anything
    /// besides its expression and persistence (a constraint, a collation) is left alone: rewriting it would drop that.
    /// </summary>
    internal static IReadOnlyList<string> Rewrite(
        IReadOnlyList<string> batches, IReadOnlyList<DeclaredTable> declared,
        IReadOnlyDictionary<(string Table, string Column), Stored> live,
        Func<DeclaredTable, IReadOnlyDictionary<string, Stored>?> probe)
    {
        var edits = new Dictionary<int, List<(int Start, int Length, string Text)>>();
        foreach (var table in declared)
        {
            if (!table.Computed.Any(c => live.ContainsKey((table.Name, c.ColumnIdentifier.Value)))) continue;
            if (probe(table) is not { } probed) continue;
            foreach (var column in table.Computed)
            {
                var name = column.ColumnIdentifier.Value;
                if (column.Constraints.Count > 0 || column.Collation is not null || column.Index is not null) continue;
                if (!live.TryGetValue((table.Name, name), out var held) || !probed.TryGetValue(name, out var desired)) continue;
                if (desired != held) continue;
                var text = $"[{name.Replace("]", "]]", StringComparison.Ordinal)}] AS {held.Definition}"
                           + (held.Persisted ? " PERSISTED" : string.Empty)
                           + (held.Persisted && !held.Nullable ? " NOT NULL" : string.Empty);
                (edits.TryGetValue(table.Batch, out var list) ? list : edits[table.Batch] = new()).Add(
                    (column.StartOffset, column.FragmentLength, text));
            }
        }
        if (edits.Count == 0) return batches;

        var result = batches.ToList();
        foreach (var (batch, list) in edits)
        {
            var text = result[batch];
            foreach (var (start, length, replacement) in list.OrderByDescending(e => e.Start))
                text = text[..start] + replacement + text[(start + length)..];
            result[batch] = text;
        }
        return result;
    }

    private static Dictionary<(string Table, string Column), Stored> ReadLive(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT SCHEMA_NAME(t.schema_id), t.name, c.name, cc.definition, cc.is_persisted, c.is_nullable
            FROM sys.computed_columns AS cc
            JOIN sys.columns AS c ON c.object_id = cc.object_id AND c.column_id = cc.column_id
            JOIN sys.tables AS t ON t.object_id = cc.object_id
            WHERE t.is_ms_shipped = 0;
            """;
        var live = new Dictionary<(string, string), Stored>(TableColumnComparer.Instance);
        using var command = new SqlCommand(sql, connection);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            live[($"{reader.GetString(0)}.{reader.GetString(1)}", reader.GetString(2))] =
                new Stored(reader.GetString(3), reader.GetBoolean(4), reader.GetBoolean(5));
        }
        return live;
    }

    /// <summary>
    /// The computed columns of <paramref name="table"/> as the engine stores them, read from a temporary copy of its
    /// desired definition — or <c>null</c> when the engine refuses that copy.
    /// </summary>
    private static Dictionary<string, Stored>? Probe(SqlConnection connection, DeclaredTable table, CancellationToken cancellationToken)
    {
        const string read = """
            SELECT c.name, cc.definition, cc.is_persisted, c.is_nullable
            FROM tempdb.sys.computed_columns AS cc
            JOIN tempdb.sys.columns AS c ON c.object_id = cc.object_id AND c.column_id = cc.column_id
            WHERE cc.object_id = OBJECT_ID(N'tempdb..#schemorph_computed_probe');
            """;
        try
        {
            using (var create = new SqlCommand(table.ProbeScript, connection)) create.ExecuteNonQuery();
            var stored = new Dictionary<string, Stored>(StringComparer.OrdinalIgnoreCase);
            using (var command = new SqlCommand(read, connection))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stored[reader.GetString(0)] = new Stored(reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3));
                }
            }
            return stored;
        }
        catch (SqlException)
        {
            return null;
        }
        finally
        {
            using var drop = new SqlCommand($"IF OBJECT_ID(N'tempdb..{ProbeTable}') IS NOT NULL DROP TABLE {ProbeTable};", connection);
            drop.ExecuteNonQuery();
        }
    }

    private static TSqlScript? Parse(string sql)
    {
        var parser = new TSql150Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out var errors);
        return errors.Count == 0 ? fragment as TSqlScript : null;
    }

    private sealed class TableColumnComparer : IEqualityComparer<(string Table, string Column)>
    {
        public static readonly TableColumnComparer Instance = new();

        public bool Equals((string Table, string Column) x, (string Table, string Column) y)
            => StringComparer.OrdinalIgnoreCase.Equals(x.Table, y.Table) && StringComparer.OrdinalIgnoreCase.Equals(x.Column, y.Column);

        public int GetHashCode((string Table, string Column) key)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Table), StringComparer.OrdinalIgnoreCase.GetHashCode(key.Column));
    }
}
