using Npgsql;

namespace Schemorph.Provider.Postgres.Shadow;

/// <summary>
/// A scratch schema in the target database — the shadow side of ADR-0007's
/// normalization: desired-state DDL is applied here (retargeted by
/// <see cref="SchemaRewriter"/>), then read back through <c>pg_catalog</c> so
/// both comparison sides speak the engine's canonical rendering.
///
/// A schema rather than a database because the R1 baseline is a DB-owner
/// connection without <c>CREATEDB</c> — the scratch-schema variant IS the
/// primary path, not the fallback. Named uniquely per instance so concurrent
/// operations cannot collide, and dropped on disposal; cleanup failure never
/// replaces the operation's own outcome (the TemporaryWorkspace rule).
/// </summary>
internal sealed class ShadowSchema : IAsyncDisposable
{
    private readonly string _connectionString;

    public string Name { get; }

    private ShadowSchema(string connectionString, string name)
    {
        _connectionString = connectionString;
        Name = name;
    }

    public static async Task<ShadowSchema> CreateAsync(
        string connectionString, CancellationToken cancellationToken = default)
    {
        var name = $"schemorph_shadow_{Guid.NewGuid():N}"[..25];
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"CREATE SCHEMA {DesiredStateRenderer.Quote(name)}", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new ShadowSchema(connectionString, name);
    }

    /// <summary>
    /// Retarget the whole desired-state set from <paramref name="sourceSchema"/>
    /// into this schema and execute it in dependency-safe statement order
    /// (<see cref="SchemaRewriter.RetargetSet"/>), all in one transaction — a
    /// desired state that half-applies is not a comparison side.
    ///
    /// After applying, CHECK constraints are re-added from their own catalog
    /// rendering (same transaction). CHECK expressions are the one constraint class
    /// whose rendering is not parse-stable — a varchar IN-list renders as
    /// <c>(ARRAY[…]::text[])</c> from the user's text but as per-element
    /// <c>(…)::text</c> casts once that rendering is parsed again. The live
    /// side always takes that second parse (apply executes DDL synthesized
    /// from shadow renderings), so the shadow must take it too, or the two
    /// sides speak different canonical texts forever and every varchar-CHECK
    /// table re-plans as an alter. One extra round-trip reaches the engine's
    /// fixed point (measured on PG 16); text-typed CHECKs are unaffected
    /// (already stable — no relabeling to erase).
    ///
    /// A partial index's predicate is the same kind of expression with the same
    /// instability — a varchar IN-list is stored as <c>= ANY ((ARRAY[…])::text[])</c>
    /// first and with per-element casts once re-parsed — so every partial index is
    /// re-created from its own catalog rendering in the same pass.
    /// </summary>
    /// <remarks>
    /// A table can call a function — from a CHECK, a column default, a generated column or an index
    /// expression — and the function has to exist when the table is created. So the declared functions
    /// (<paramref name="routines"/>) are created here first, each in its desired shape, with routine
    /// bodies unchecked (<c>check_function_bodies</c> off, as pg_dump does): a body may read a table
    /// that does not exist yet, and nothing here runs one. A call in the tables' DDL then resolves to
    /// the shadow's copy whether it is written with the schema (the rewrite moves it) or bare (the
    /// search_path puts the shadow first). A function that cannot be created before the tables — its
    /// signature names a table's row type, its SQL-standard body reads a table — is left out; a table
    /// that calls it fails here as before, naming what is missing.
    /// </remarks>
    /// <returns>The declared functions the tables call, each with the tables that call it — the ones
    /// apply has to create before those tables when the database does not hold them yet — and the names of
    /// every declared function that could be created before the tables.</returns>
    public async Task<Applied> ApplyAsync(
        IReadOnlyList<string> sqlTexts, string sourceSchema, CancellationToken cancellationToken = default,
        IReadOnlyList<Core.Providers.ProgrammableObjectInfo>? routines = null)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setting = new NpgsqlCommand(
            $"SET LOCAL search_path TO {DesiredStateRenderer.Quote(Name)}, {DesiredStateRenderer.Quote(sourceSchema)}",
            connection, transaction))
        {
            await setting.ExecuteNonQueryAsync(cancellationToken);
        }

        var created = await CreateFunctionsAsync(connection, transaction, sourceSchema, routines, cancellationToken);
        var rewritten = SchemaRewriter.RetargetSet(
            sqlTexts, sourceSchema, Name,
            created.Count > 0 ? RoutineNamesOf(created) : null);

        // A desired state with no table files is a state too — "nothing of these kinds
        // should exist" — and the shadow for it is simply empty. Npgsql refuses an
        // empty command, so there is nothing to send rather than something to fail.
        if (!string.IsNullOrWhiteSpace(rewritten))
        {
            await using var command = new NpgsqlCommand(rewritten, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await NormalizeCheckConstraintsAsync(connection, transaction, cancellationToken);
        await NormalizePartialIndexesAsync(connection, transaction, cancellationToken);
        IReadOnlyList<CalledRoutine> called = created.Count == 0
            ? Array.Empty<CalledRoutine>()
            : await ReadCalledAsync(connection, transaction, created, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new Applied(called, created.Select(c => c.Object.ObjectName).ToHashSet(StringComparer.Ordinal));
    }

    /// <param name="Called">The declared functions the desired tables call.</param>
    /// <param name="CreatedFirst">The declared functions (object names) that could be created before the tables.</param>
    internal sealed record Applied(IReadOnlyList<CalledRoutine> Called, IReadOnlySet<string> CreatedFirst);

    /// <summary>A declared function the desired tables call, and the tables that call it (sorted).</summary>
    /// <param name="ArgumentTypes">The engine's argument type oids (<c>proargtypes</c>) — what says whether
    /// the target schema already holds this overload.</param>
    internal sealed record CalledRoutine(
        Core.Providers.ProgrammableObjectInfo Object, string ArgumentTypes, IReadOnlyList<string> CallingTables);

    private sealed record CreatedRoutine(Core.Providers.ProgrammableObjectInfo Object, IReadOnlyList<uint> Oids);

    private static IReadOnlySet<string> RoutineNamesOf(IEnumerable<CreatedRoutine> created)
        => created.SelectMany(c => PostgresProgrammables.DeclaredRoutinesOf([c.Object]).Select(r => r.Name))
            .ToHashSet(StringComparer.Ordinal);

    private async Task<IReadOnlyList<CreatedRoutine>> CreateFunctionsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sourceSchema,
        IReadOnlyList<Core.Providers.ProgrammableObjectInfo>? routines, CancellationToken cancellationToken)
    {
        // A procedure cannot be called from an expression, so only functions can be what a table calls.
        var functions = (routines ?? Array.Empty<Core.Providers.ProgrammableObjectInfo>())
            .Where(o => o.ObjectType is "ScalarFunction" or "TableValuedFunction")
            .OrderBy(o => o.ObjectName, StringComparer.Ordinal)
            .ToList();
        if (functions.Count == 0) return Array.Empty<CreatedRoutine>();

        await using (var setting = new NpgsqlCommand("SET LOCAL check_function_bodies = off", connection, transaction))
        {
            await setting.ExecuteNonQueryAsync(cancellationToken);
        }

        var inShadow = functions
            .SelectMany(f => PostgresProgrammables.DeclaredRoutinesOf([f]).Select(r => r.Name))
            .ToHashSet(StringComparer.Ordinal);
        var created = new List<CreatedRoutine>();
        foreach (var function in functions)
        {
            var before = await ShadowFunctionOidsAsync(connection, transaction, cancellationToken);
            await transaction.SaveAsync("schemorph_routine", cancellationToken);
            try
            {
                var sql = ViewRedefinePlanner.RetargetRoutineForShadow(function.ApplyScript, sourceSchema, Name, inShadow);
                await using var create = new NpgsqlCommand(sql, connection, transaction);
                await create.ExecuteNonQueryAsync(cancellationToken);
                await transaction.ReleaseAsync("schemorph_routine", cancellationToken);
            }
            catch (PostgresException)
            {
                // See the remarks on ApplyAsync: left out, and a table that calls it reports why.
                await transaction.RollbackAsync("schemorph_routine", cancellationToken);
                continue;
            }
            var after = await ShadowFunctionOidsAsync(connection, transaction, cancellationToken);
            created.Add(new CreatedRoutine(function, after.Except(before).ToList()));
        }

        await using (var reset = new NpgsqlCommand("SET LOCAL check_function_bodies TO DEFAULT", connection, transaction))
        {
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }
        return created;
    }

    private async Task<HashSet<uint>> ShadowFunctionOidsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var read = new NpgsqlCommand(
            "SELECT p.oid FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @schema",
            connection, transaction);
        read.Parameters.AddWithValue("schema", Name);
        var oids = new HashSet<uint>();
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) oids.Add(reader.GetFieldValue<uint>(0));
        return oids;
    }

    /// <summary>
    /// Which of the created functions the shadow's tables depend on — the engine records it
    /// (<c>pg_depend</c>) for a CHECK, a default or generated expression and an index expression alike.
    /// </summary>
    private async Task<IReadOnlyList<CalledRoutine>> ReadCalledAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<CreatedRoutine> created,
        CancellationToken cancellationToken)
    {
        const string readCalls = """
            SELECT d.refobjid, p.proargtypes::text, t.relname
            FROM pg_depend d
            JOIN pg_proc p ON p.oid = d.refobjid
            JOIN pg_class t ON t.oid = CASE d.classid
                WHEN 'pg_constraint'::regclass THEN (SELECT c.conrelid FROM pg_constraint c WHERE c.oid = d.objid)
                WHEN 'pg_attrdef'::regclass THEN (SELECT a.adrelid FROM pg_attrdef a WHERE a.oid = d.objid)
                WHEN 'pg_class'::regclass THEN COALESCE(
                    (SELECT i.indrelid FROM pg_index i WHERE i.indexrelid = d.objid), d.objid)
                END
            JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE d.refclassid = 'pg_proc'::regclass AND n.nspname = @schema AND t.relkind IN ('r', 'p')
            """;

        var byOid = created.SelectMany(c => c.Oids.Select(oid => (oid, c.Object)))
            .ToDictionary(x => x.oid, x => x.Object);
        var calls = new Dictionary<uint, (string Types, SortedSet<string> Tables)>();
        await using (var read = new NpgsqlCommand(readCalls, connection, transaction))
        {
            read.Parameters.AddWithValue("schema", Name);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var oid = reader.GetFieldValue<uint>(0);
                if (!byOid.ContainsKey(oid)) continue;
                if (!calls.TryGetValue(oid, out var entry))
                {
                    entry = (reader.GetString(1), new SortedSet<string>(StringComparer.Ordinal));
                    calls[oid] = entry;
                }
                entry.Tables.Add(reader.GetString(2));
            }
        }
        return calls
            .Select(c => new CalledRoutine(byOid[c.Key], c.Value.Types, c.Value.Tables.ToList()))
            .OrderBy(c => c.Object.ObjectName, StringComparer.Ordinal)
            .ToList();
    }

    private async Task NormalizeCheckConstraintsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        const string readChecks = """
            SELECT c.relname, con.conname, pg_get_constraintdef(con.oid)
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND con.contype = 'c' AND (con.conislocal OR NOT c.relispartition)
            ORDER BY c.relname, con.conname
            """;

        var readds = new List<string>();
        await using (var read = new NpgsqlCommand(readChecks, connection, transaction))
        {
            read.Parameters.AddWithValue("schema", Name);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var table = $"{DesiredStateRenderer.Quote(Name)}.{DesiredStateRenderer.Quote(reader.GetString(0))}";
                var constraint = DesiredStateRenderer.Quote(reader.GetString(1));
                var definition = reader.GetString(2);
                readds.Add(
                    $"ALTER TABLE {table} DROP CONSTRAINT {constraint};\n" +
                    $"ALTER TABLE {table} ADD CONSTRAINT {constraint} {definition};");
            }
        }
        if (readds.Count == 0) return;

        // Re-adding a CHECK validates it, and validating one that calls a SQL function inlines the
        // function's body — a body that reads a table by the target schema's name, which the scratch
        // schema stands in for, fails here although nothing is wrong with it (the target schema may not
        // hold that table yet). Such a constraint keeps the rendering it was created with: the
        // normalization is a rendering fixed point, not a check, and every other one still takes it.
        // All at once first — one round-trip on the common path; one at a time only when that fails.
        if (await TryAsync(connection, transaction, string.Join("\n", readds), cancellationToken)) return;
        foreach (var readd in readds)
        {
            await TryAsync(connection, transaction, readd, cancellationToken);
        }
    }

    private static async Task<bool> TryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await transaction.SaveAsync("schemorph_normalize", cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.ReleaseAsync("schemorph_normalize", cancellationToken);
            return true;
        }
        catch (PostgresException)
        {
            await transaction.RollbackAsync("schemorph_normalize", cancellationToken);
            return false;
        }
    }

    private async Task NormalizePartialIndexesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        // Only indexes with a predicate: an index without one renders parse-stably, and an index that backs a
        // constraint has none (a constraint takes no WHERE).
        const string readPartialIndexes = """
            SELECT ic.relname, pg_get_indexdef(i.indexrelid), quote_ident(n.nspname) || '.' || quote_ident(c.relname)
            FROM pg_index i
            JOIN pg_class ic ON ic.oid = i.indexrelid
            JOIN pg_class c ON c.oid = i.indrelid
            JOIN pg_namespace n ON n.oid = ic.relnamespace
            WHERE n.nspname = @schema AND i.indpred IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM pg_inherits attached WHERE attached.inhrelid = i.indexrelid)
            ORDER BY ic.relname
            """;

        var recreates = new List<string>();
        await using (var read = new NpgsqlCommand(readPartialIndexes, connection, transaction))
        {
            read.Parameters.AddWithValue("schema", Name);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var index = $"{DesiredStateRenderer.Quote(Name)}.{DesiredStateRenderer.Quote(reader.GetString(0))}";
                recreates.Add($"DROP INDEX {index};\n{CatalogReader.OnEveryPartition(reader.GetString(1), reader.GetString(2))};");
            }
        }
        if (recreates.Count == 0) return;

        await using var normalize = new NpgsqlCommand(
            string.Join("\n", recreates), connection, transaction);
        await normalize.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {DesiredStateRenderer.Quote(Name)} CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
        catch
        {
            // Cleanup must never speak over the operation's own outcome. An
            // orphaned schemorph_shadow_* schema is visible and harmless; a
            // masked failure is neither.
        }
    }
}
