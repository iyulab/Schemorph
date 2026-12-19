using System.Text;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// Renders a catalog snapshot as desired-state files: one file per table,
/// complete and self-applicable, under the conventional kind layout.
/// Pure — it never touches a connection.
/// </summary>
internal static class DesiredStateRenderer
{
    public static IReadOnlyList<DesiredStateFile> Render(IReadOnlyList<PostgresTable> tables)
    {
        var files = new List<DesiredStateFile>(tables.Count);
        foreach (var table in tables)
        {
            files.Add(new DesiredStateFile(
                $"tables/{DesiredStateFile.SafeSegment($"{table.Schema}.{table.Name}")}.sql",
                RenderTable(table)));
        }
        return files;
    }

    /// <summary>
    /// The programmable objects as desired-state files, one per object, each the engine's own
    /// reconstruction of it — a definition is transcribed, never re-spelled, so what is applied
    /// back is what the engine itself said the object is.
    /// </summary>
    /// <remarks>
    /// A file declares one routine signature, so a name with several overloads gets a file per
    /// overload, named by its identity arguments: <c>functions/{schema}.{name}({arguments}).sql</c>.
    /// </remarks>
    public static IReadOnlyList<DesiredStateFile> RenderProgrammables(PostgresProgrammableDefinitions definitions)
    {
        var files = new List<DesiredStateFile>();

        foreach (var view in definitions.Views)
        {
            var options = view.Options is null ? "" : $" WITH ({view.Options})";
            files.Add(new DesiredStateFile(
                $"views/{DesiredStateFile.SafeSegment($"{view.Schema}.{view.Name}")}.sql",
                $"CREATE VIEW {Quote(view.Schema)}.{Quote(view.Name)}{options} AS\n{Statement(view.Query)}"));
        }

        foreach (var overloads in definitions.Routines.GroupBy(r => r.Name, StringComparer.Ordinal))
        {
            var several = overloads.Count() > 1;
            foreach (var routine in overloads)
            {
                var name = several ? $"{routine.Name}({routine.IdentityArguments})" : routine.Name;
                files.Add(new DesiredStateFile(
                    $"{(routine.IsProcedure ? "procedures" : "functions")}/{DesiredStateFile.SafeSegment($"{routine.Schema}.{name}")}.sql",
                    Statement(routine.Definition)));
            }
        }

        foreach (var trigger in definitions.Triggers)
        {
            files.Add(new DesiredStateFile(
                $"triggers/{DesiredStateFile.SafeSegment($"{trigger.Schema}.{trigger.Table}.{trigger.Name}")}.sql",
                Statement(trigger.Definition)));
        }

        return files;
    }

    /// <summary>A catalog rendering as one statement: trimmed, ending with <c>;</c> and a newline.</summary>
    private static string Statement(string rendering)
        => rendering.Trim().TrimEnd(';').TrimEnd() + ";\n";

    /// <summary>
    /// Always quote. Postgres folds unquoted identifiers to lower case, so an
    /// unquoted rendering of a mixed-case schema does not survive a round trip.
    /// </summary>
    internal static string Quote(string identifier)
        => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// One column as it appears in a CREATE TABLE body — shared with ADD COLUMN
    /// synthesis so a column added later is spelled exactly like one created
    /// up front.
    /// </summary>
    internal static string RenderColumn(PostgresColumn column)
    {
        var sql = new StringBuilder();
        sql.Append(Quote(column.Name)).Append(' ').Append(column.DataType);
        if (column.NotNull) sql.Append(" NOT NULL");
        if (column.Default is not null) sql.Append(" DEFAULT ").Append(column.Default);
        if (column.GeneratedAs is not null)
        {
            // Always spelled out: PostgreSQL 18 changed what the unmarked form means
            // (virtual instead of stored), so a column written without the keyword
            // would be a different column on two server versions.
            sql.Append(" GENERATED ALWAYS AS (").Append(column.GeneratedAs).Append(") ")
                .Append(column.GeneratedKind == PostgresGeneratedKind.Virtual ? "VIRTUAL" : "STORED");
        }
        if (column.Identity != PostgresIdentity.None)
        {
            sql.Append(IdentityClause(column));
        }
        return sql.ToString();
    }

    /// <summary>A partition's column as <c>PARTITION OF</c> lists it: no type, only what differs from the parent's.</summary>
    internal static string RenderPartitionColumn(PostgresColumn column)
    {
        var type = " " + column.DataType;
        var rendered = RenderColumn(column);
        var at = Quote(column.Name).Length;
        return rendered.Remove(at, type.Length);
    }

    internal static string IdentityClause(PostgresColumn column)
    {
        var sql = new StringBuilder(column.Identity == PostgresIdentity.Always
            ? " GENERATED ALWAYS AS IDENTITY"
            : " GENERATED BY DEFAULT AS IDENTITY");
        if (column.IdentityOptions is not null)
        {
            sql.Append(" (").Append(column.IdentityOptions).Append(')');
        }
        return sql.ToString();
    }

    private static string RenderTable(PostgresTable table)
    {
        var qualified = $"{Quote(table.Schema)}.{Quote(table.Name)}";
        var sql = new StringBuilder();

        var partitioned = table.PartitionKey is null ? "" : $" PARTITION BY {table.PartitionKey}";
        if (table.PartitionOf is { } partition)
        {
            sql.Append("CREATE TABLE ").Append(qualified)
               .Append(" PARTITION OF ").Append(Quote(table.Schema)).Append('.').Append(Quote(partition.Parent));
            if (table.Columns.Count > 0)
            {
                sql.Append(" (\n    ").AppendJoin(",\n    ", table.Columns.Select(RenderPartitionColumn)).Append("\n)");
            }
            sql.Append(' ').Append(partition.Bound).Append(partitioned).AppendLine(";");
        }
        else if (table.Columns.Count == 0)
        {
            sql.Append("CREATE TABLE ").Append(qualified).Append(" ()").Append(partitioned).AppendLine(";");
        }
        else
        {
            sql.Append("CREATE TABLE ").Append(qualified).AppendLine(" (");
            for (var i = 0; i < table.Columns.Count; i++)
            {
                sql.Append("    ").Append(RenderColumn(table.Columns[i]))
                   .AppendLine(i == table.Columns.Count - 1 ? "" : ",");
            }
            sql.Append(')').Append(partitioned).AppendLine(";");
        }

        foreach (var constraint in table.Constraints)
        {
            sql.AppendLine()
               .Append("ALTER TABLE ").Append(qualified)
               .Append(" ADD CONSTRAINT ").Append(Quote(constraint.Name)).Append(' ')
               .Append(constraint.Definition).AppendLine(";");
        }

        foreach (var index in table.Indexes)
        {
            sql.AppendLine();
            if (!index.IsValid)
            {
                // The definition alone would read as a good index. It is not one: the engine ignores it.
                if (table.PartitionKey is null)
                {
                    sql.AppendLine("-- This index is INVALID in the database (a failed concurrent build). Applying a")
                       .AppendLine("-- desired state that declares it rebuilds it.");
                }
                else
                {
                    sql.AppendLine("-- This index is INVALID in the database: not every partition has it attached.");
                }
            }
            sql.Append(index.Definition.TrimEnd(';', ' ', '\r', '\n')).AppendLine(";");
        }

        return sql.ToString();
    }
}
