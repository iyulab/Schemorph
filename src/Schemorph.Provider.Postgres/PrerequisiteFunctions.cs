using Npgsql;
using Schemorph.Core.Providers;
using Schemorph.Provider.Postgres.Shadow;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// The declared functions the declarative stage has to create before the tables. A table can call a
/// function — from a CHECK, a column default, a generated column or an index expression — and the
/// function must exist when that statement runs, but declared functions are otherwise created by
/// re-definition, which runs after the declarative stage (ADR-0002). So a function a desired table calls,
/// and the target schema does not hold with those argument types, is created on the table's way; the
/// re-definition stage then defines it again from the same file, which is idempotent here
/// (<c>CREATE OR REPLACE</c>), and records it. The SQL Server provider's engine does the same thing for
/// the same reason.
///
/// Its body is not checked when it is created this early (<c>check_function_bodies</c> off for that
/// statement only, as pg_dump does): it may read a table the same script creates after it. The
/// re-definition stage defines it again with bodies checked, once every table exists.
///
/// The declared functions such a function's body calls go with it when the target schema holds none by
/// that name: a default, a generated column or an index on a table that has rows runs the function as
/// the statement executes. A body in a string (<c>AS $$ … $$</c>) records no dependency the engine or the
/// parser can read, so its callees are found by name: a declared function whose name stands before a
/// parenthesis in the body. Finding one too many costs nothing — it is only one the database does not hold
/// and that could be created before the tables, defined again by the re-definition stage — while missing one
/// fails the statement.
/// </summary>
internal static class PrerequisiteFunctions
{
    /// <param name="Sql">The statement that creates it.</param>
    /// <param name="CallingTables">The desired tables whose statements need it, sorted.</param>
    internal sealed record Prerequisite(string ObjectName, string Sql, IReadOnlyList<string> CallingTables);

    public static async Task<IReadOnlyList<Prerequisite>> ReadAsync(
        string connectionString, string schema, ShadowSchema.Applied shadow,
        IReadOnlyList<ProgrammableObjectInfo> declared, CancellationToken cancellationToken, IApplySession? session)
    {
        var called = shadow.Called;
        if (called.Count == 0) return Array.Empty<Prerequisite>();

        await using var lease = await PostgresReadConnection.OpenAsync(connectionString, session, cancellationToken);
        var missing = new List<ShadowSchema.CalledRoutine>();
        foreach (var routine in called)
        {
            if (!await HoldsAsync(lease.Connection, schema, NameOf(routine.Object), routine.ArgumentTypes, cancellationToken))
            {
                missing.Add(routine);
            }
        }
        if (missing.Count == 0) return Array.Empty<Prerequisite>();

        // What the missing functions call, by declared object name, transitively — each placed before its callers.
        var functions = declared.Where(o => o.ObjectType is "ScalarFunction" or "TableValuedFunction").ToList();
        var byName = functions.ToDictionary(o => o.ObjectName, StringComparer.Ordinal);
        var ordered = new List<(ProgrammableObjectInfo Object, IReadOnlyList<string> Tables)>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        async Task PlaceAsync(ProgrammableObjectInfo function, IReadOnlyList<string> tables)
        {
            if (!placed.Add(function.ObjectName)) return;
            foreach (var callee in CalleesOf(function, functions, shadow.CreatedFirst))
            {
                if (!await HoldsAnyAsync(lease.Connection, schema, NameOf(callee), cancellationToken))
                {
                    await PlaceAsync(callee, tables);
                }
            }
            ordered.Add((function, tables));
        }
        foreach (var routine in missing)
        {
            await PlaceAsync(routine.Object, routine.CallingTables);
        }

        return ordered
            .Select(o => new Prerequisite(o.Object.ObjectName, Unchecked(o.Object.ApplyScript), o.Tables))
            .ToList();
    }

    /// <summary>
    /// The declared functions <paramref name="function"/> calls that could be created before the tables: what
    /// its parsed dependencies name, and every declared function whose name stands before a parenthesis in its
    /// text (a string body is opaque to the parser).
    /// </summary>
    private static IEnumerable<ProgrammableObjectInfo> CalleesOf(
        ProgrammableObjectInfo function, IReadOnlyList<ProgrammableObjectInfo> functions, IReadOnlySet<string> createdFirst)
    {
        var own = NameOf(function);
        return functions
            .Where(f => f.ObjectName != function.ObjectName && createdFirst.Contains(f.ObjectName))
            .Where(f => function.DependsOn.Contains(f.ObjectName, StringComparer.Ordinal)
                || (NameOf(f) is var name && name != own && CallsByName(function.FileText, name)))
            .OrderBy(f => f.ObjectName, StringComparer.Ordinal);
    }

    private static bool CallsByName(string text, string name)
        => System.Text.RegularExpressions.Regex.IsMatch(
            text,
            $@"(?<![\w$]){System.Text.RegularExpressions.Regex.Escape(name)}""?\s*\(",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string Unchecked(string createScript)
    {
        var body = createScript.TrimEnd();
        if (!body.EndsWith(';')) body += ";";
        return "SET LOCAL check_function_bodies = off;\n" + body + "\nSET LOCAL check_function_bodies TO DEFAULT;";
    }

    private static string NameOf(ProgrammableObjectInfo function)
        => PostgresProgrammables.DeclaredRoutinesOf([function]).Single().Name;

    private static async Task<bool> HoldsAsync(
        NpgsqlConnection connection, string schema, string name, string argumentTypes, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = @schema AND p.proname = @name AND p.proargtypes::text = @types)
            """, connection);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("types", argumentTypes);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<bool> HoldsAnyAsync(
        NpgsqlConnection connection, string schema, string name, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = @schema AND p.proname = @name)
            """, connection);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("name", name);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
