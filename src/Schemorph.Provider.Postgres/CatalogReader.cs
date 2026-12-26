using Npgsql;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// Reads a schema out of pg_catalog. The only place in this provider that knows
/// about a connection — everything downstream works on <see cref="PostgresTable"/>.
///
/// Every rendering (types, constraint definitions, index statements) comes from
/// the engine's own functions rather than being re-spelled here. That is the
/// technique ADR-0007 chose: the engine is the normalizer, so the comparison
/// layer holds no parser and no dialect table.
/// </summary>
internal static class CatalogReader
{
    /// <param name="normalizeSameSchemaReferences">
    /// Comparison mode: sets the connection's search_path to
    /// <paramref name="schema"/> before reading, so the engine renders
    /// same-schema references (FK targets, regclass literals in defaults,
    /// functions inside index expressions) UNQUALIFIED. Two snapshots read this
    /// way — the shadow schema and the live one — become directly comparable
    /// text without any parser in the comparison layer (ADR-0007). Inspect keeps
    /// the default: qualified, self-contained files.
    ///
    /// One rendering does not obey search_path and is normalized by hand
    /// instead: an index's ON clause (see <see cref="UnqualifyTable"/>).
    /// </param>
    /// <param name="resolvedAlsoIn">
    /// Comparison mode, shadow side: the target schema the shadow stands in for. It goes on the
    /// search_path after <paramref name="schema"/>, so a name the shadow does not hold but the
    /// target schema does — a type or function an extension installed there, an operator class —
    /// renders bare, as it does when the target schema itself is read. Without it the same column
    /// reads <c>public.vector</c> on one side and <c>vector</c> on the other, and every comparison
    /// plans a change that apply cannot make go away.
    /// </param>
    public static async Task<IReadOnlyList<PostgresTable>> ReadTablesAsync(
        string connectionString, string schema,
        bool normalizeSameSchemaReferences = false,
        CancellationToken cancellationToken = default,
        IApplySession? session = null,
        string? resolvedAlsoIn = null)
    {
        await using var lease = await PostgresReadConnection.OpenAsync(connectionString, session, cancellationToken);
        var connection = lease.Connection;

        if (normalizeSameSchemaReferences)
        {
            // Not parameterizable (SET takes no parameters); the identifier is
            // quoted with the same rule the renderer uses everywhere.
            await lease.SetSearchPathAsync(
                cancellationToken, resolvedAlsoIn is null ? [schema] : [schema, resolvedAlsoIn]);
        }

        var partitioning = await ReadPartitioningAsync(connection, schema, cancellationToken);
        var columns = await ReadColumnsAsync(connection, schema, cancellationToken);
        if (partitioning.Count > 0) await ReadPartitionColumnsAsync(connection, schema, columns, cancellationToken);
        var unlogged = await ReadUnloggedAsync(connection, schema, cancellationToken);
        var constraints = await ReadConstraintsAsync(connection, schema, cancellationToken);
        var (indexes, attachedIndexes) = await ReadIndexesAsync(
            connection, schema, normalizeSameSchemaReferences, cancellationToken);

        // Self-exclusion: Schemorph's own bookkeeping is invisible to inspect
        // and comparison alike — the same rule the SQL Server provider applies
        // (a desired state must never describe the tool's ledger).
        var tableNames = columns.Keys
            .Union(constraints.Keys, StringComparer.Ordinal)
            .Union(indexes.Keys, StringComparer.Ordinal)
            .Union(partitioning.Keys, StringComparer.Ordinal)
            .Union(unlogged, StringComparer.Ordinal)
            .Where(n => !Schemorph.Core.Ledger.LedgerObjects.IsLedgerObject(n))
            .OrderBy(n => n, StringComparer.Ordinal);

        return tableNames
            .Select(name => new PostgresTable(
                schema,
                name,
                columns.TryGetValue(name, out var c) ? c : [],
                constraints.TryGetValue(name, out var k) ? k : [],
                indexes.TryGetValue(name, out var i) ? i : [])
            {
                Unlogged = unlogged.Contains(name),
                PartitionKey = partitioning.GetValueOrDefault(name).Key,
                PartitionOf = partitioning.GetValueOrDefault(name).Of,
                AttachedIndexes = attachedIndexes.TryGetValue(name, out var a) ? a : [],
            })
            .ToList();
    }

    private const string UnloggedSql = """
        SELECT c.relname
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = @schema AND c.relkind = 'r' AND c.relpersistence = 'u'
        """;

    private static async Task<HashSet<string>> ReadUnloggedAsync(
        NpgsqlConnection connection, string schema, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var row in QueryAsync(connection, UnloggedSql, schema, cancellationToken)) names.Add(row.GetString(0));
        return names;
    }

    // The partitioned tables and the partitions of the schema. A foreign table can be a partition too, and a partition
    // can live in another schema than its parent; neither can be written as a file of this schema. A table that inherits
    // without being a partition is here to be refused: read as a table of its own, it would lose its parent.
    private const string PartitioningSql = """
        SELECT c.relname,
               CASE WHEN c.relkind = 'p' THEN pg_get_partkeydef(c.oid) END,
               parent.relname,
               pg_get_expr(c.relpartbound, c.oid),
               c.relkind = 'f' OR parent.relnamespace <> c.relnamespace,
               NOT c.relispartition AND EXISTS (SELECT 1 FROM pg_inherits child WHERE child.inhrelid = c.oid)
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        LEFT JOIN pg_inherits i ON i.inhrelid = c.oid AND c.relispartition
        LEFT JOIN pg_class parent ON parent.oid = i.inhparent
        WHERE n.nspname = @schema AND (c.relkind = 'p' OR c.relispartition AND c.relkind IN ('r', 'f')
               OR c.relkind = 'r' AND EXISTS (SELECT 1 FROM pg_inherits child WHERE child.inhrelid = c.oid))
        ORDER BY c.relname
        """;

    private static async Task<Dictionary<string, (string? Key, PostgresPartition? Of)>> ReadPartitioningAsync(
        NpgsqlConnection connection, string schema, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, (string?, PostgresPartition?)>(StringComparer.Ordinal);
        var outside = new List<string>();
        var inheriting = new List<string>();
        await foreach (var row in QueryAsync(connection, PartitioningSql, schema, cancellationToken))
        {
            var name = row.GetString(0);
            if (row.GetBoolean(5)) inheriting.Add(DesiredStateRenderer.Quote(name));
            if (!row.IsDBNull(4) && row.GetBoolean(4)) outside.Add(DesiredStateRenderer.Quote(name));
            result[name] = (row.IsDBNull(1) ? null : row.GetString(1),
                row.IsDBNull(2) ? null : new PostgresPartition(row.GetString(2), row.GetString(3)));
        }
        if (inheriting.Count > 0)
            throw PostgresProvider.Unsupported($"table inheritance ({string.Join(", ", inheriting)} in schema {schema})");
        return outside.Count == 0
            ? result
            : throw PostgresProvider.Unsupported(
                $"a partition that is a foreign table or whose parent is in another schema ({string.Join(", ", outside)} in schema {schema})");
    }

    // What a partition's columns say differently from its parent's. Everything else about them is the parent's: they
    // cannot be added, dropped, renamed or retyped on the partition. A default the parent has and the partition does not
    // is an explicit NULL, which is how a file says it. Identity is inherited since PostgreSQL 17; before that a
    // partition could be given one of its own, which no CREATE TABLE ... PARTITION OF can declare.
    private const string PartitionColumnsSql = """
        SELECT c.relname, a.attname, format_type(a.atttypid, a.atttypmod),
               a.attnotnull AND NOT pa.attnotnull,
               CASE WHEN own.expression IS DISTINCT FROM inherited.expression THEN coalesce(own.expression, 'NULL') END,
               a.attgenerated,
               a.attidentity <> '' AND current_setting('server_version_num')::integer < 170000
        FROM pg_attribute a
        JOIN pg_class c ON c.oid = a.attrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_inherits i ON i.inhrelid = c.oid
        JOIN pg_attribute pa ON pa.attrelid = i.inhparent AND pa.attname = a.attname
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        LEFT JOIN pg_attrdef pd ON pd.adrelid = pa.attrelid AND pd.adnum = pa.attnum
        CROSS JOIN LATERAL (SELECT pg_get_expr(d.adbin, d.adrelid) AS expression) own
        CROSS JOIN LATERAL (SELECT pg_get_expr(pd.adbin, pd.adrelid) AS expression) inherited
        WHERE n.nspname = @schema AND c.relispartition AND a.attnum > 0 AND NOT a.attisdropped
          AND (a.attnotnull AND NOT pa.attnotnull OR own.expression IS DISTINCT FROM inherited.expression
               OR a.attidentity <> '' AND current_setting('server_version_num')::integer < 170000)
        ORDER BY c.relname, a.attnum
        """;

    private static async Task ReadPartitionColumnsAsync(
        NpgsqlConnection connection, string schema, Dictionary<string, List<PostgresColumn>> columns,
        CancellationToken cancellationToken)
    {
        await foreach (var row in QueryAsync(connection, PartitionColumnsSql, schema, cancellationToken))
        {
            if (row.GetBoolean(6))
            {
                throw PostgresProvider.Unsupported(
                    $"an identity column of a partition's own ({row.GetString(0)}.{row.GetString(1)})");
            }
            var (defaultExpression, generationExpression, kind) =
                RouteExpression(row.GetChar(5), row.IsDBNull(4) ? null : row.GetString(4));
            Bucket(columns, row.GetString(0)).Add(new PostgresColumn(
                row.GetString(1), row.GetString(2), row.GetBoolean(3), defaultExpression,
                GeneratedAs: generationExpression, GeneratedKind: kind));
        }
    }

    // attidentity/attgenerated route the pg_attrdef expression: for a generated
    // column it is the generation expression, not a DEFAULT — rendering it as
    // DEFAULT is wrong SQL. Identity sequence options come from the
    // internally-dependent ('i') sequence so non-default START/INCREMENT/…
    // survive a round trip; seqtypid lets the renderer tell a real MAXVALUE
    // from the type's own ceiling. The last column says whether the stored expression calls a volatile
    // function — read from the engine's own expression tree (the function ids it resolved, operators' too)
    // against pg_proc, not from the text: adding such a column gives each existing row its own value, a rewrite.
    private const string ColumnsSql = """
        SELECT c.relname, a.attname,
               format_type(a.atttypid, a.atttypmod),
               a.attnotnull,
               pg_get_expr(d.adbin, d.adrelid),
               a.attidentity, a.attgenerated,
               s.seqstart, s.seqincrement, s.seqmin, s.seqmax, s.seqcache, s.seqcycle,
               format_type(s.seqtypid, NULL),
               EXISTS (SELECT 1 FROM regexp_matches(d.adbin::text, ':(?:func|opfunc)id ([0-9]+)', 'g') AS m(id)
                       JOIN pg_proc p ON p.oid = m.id[1]::oid WHERE p.provolatile = 'v'),
               CASE WHEN a.attcollation <> t.typcollation THEN a.attcollation::regcollation::text END
        FROM pg_attribute a
        JOIN pg_type t ON t.oid = a.atttypid
        JOIN pg_class c ON c.oid = a.attrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        LEFT JOIN pg_depend dep ON a.attidentity <> ''
             AND dep.classid = 'pg_class'::regclass AND dep.refclassid = 'pg_class'::regclass
             AND dep.refobjid = a.attrelid AND dep.refobjsubid = a.attnum AND dep.deptype = 'i'
        LEFT JOIN pg_sequence s ON s.seqrelid = dep.objid
        WHERE n.nspname = @schema AND c.relkind IN ('r', 'p') AND NOT c.relispartition
          AND a.attnum > 0 AND NOT a.attisdropped
        ORDER BY c.relname, a.attnum
        """;

    // conindid <> 0 identifies the index a constraint owns; emitting that index
    // separately would produce a file that cannot be applied twice — the
    // constraint creates it, then CREATE INDEX collides.
    //
    // The last two columns are the qualified and bare table names as
    // pg_get_indexdef itself renders them (quote_ident is the function it uses),
    // which is what lets comparison mode cut that one qualifier out of the
    // definition without guessing at quoting or parsing the statement.
    //
    // An index the engine made for a partition because its parent has one is attached to the parent's and belongs to it:
    // the last column is the one at the top, null for an index of the table's own.
    private const string IndexesSql = """
        SELECT c.relname, i.relname, pg_get_indexdef(i.oid),
               quote_ident(n.nspname) || '.' || quote_ident(c.relname),
               quote_ident(c.relname),
               x.indisvalid,
               (SELECT top.relname FROM pg_class top
                WHERE top.oid = pg_partition_root(i.oid) AND top.oid <> i.oid)
        FROM pg_index x
        JOIN pg_class c ON c.oid = x.indrelid
        JOIN pg_class i ON i.oid = x.indexrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = @schema AND c.relkind IN ('r', 'p')
          AND NOT EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conindid = i.oid)
        ORDER BY c.relname, i.relname
        """;

    // Not-null constraints are left out: a column's NOT NULL is read from attnotnull, which is what
    // PostgresColumn carries. Before PostgreSQL 18 a table's NOT NULL had no pg_constraint row; since 18 it
    // has one (contype 'n', conrelid set) next to the flag, so reading every row would hand each NOT NULL
    // column back twice — once on the column and once as a table constraint of its own.
    //
    // So are the constraints the engine derived from another one: those a partition got from its parent, and the extra
    // foreign keys a table that references a partitioned table gets, one per partition (conparentid is set on those,
    // but not on an inherited CHECK, which only conislocal tells apart).
    //
    // A constraint trigger has a row here as well (contype 't'); it is a trigger, read and declared as one.
    //
    // The last column says whether a foreign key's triggers fire, those of its parts for partitions included ('R' fires only
    // while a replica applies what it received).
    internal const string ConstraintsSql = """
        SELECT c.relname, con.conname, pg_get_constraintdef(con.oid),
               con.contype <> 'f' OR NOT EXISTS (
                   WITH RECURSIVE part AS (
                       SELECT con.oid
                       UNION ALL
                       SELECT child.oid FROM pg_constraint child JOIN part ON child.conparentid = part.oid)
                   SELECT 1 FROM part JOIN pg_trigger t ON t.tgconstraint = part.oid WHERE t.tgenabled IN ('D', 'R'))
        FROM pg_constraint con
        JOIN pg_class c ON c.oid = con.conrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = @schema AND c.relkind IN ('r', 'p') AND con.contype <> 'n' AND con.contype <> 't'
          AND con.conparentid = 0 AND (con.conislocal OR NOT c.relispartition)
        ORDER BY c.relname, con.conname
        """;

    private static async Task<Dictionary<string, List<PostgresColumn>>> ReadColumnsAsync(
        NpgsqlConnection connection, string schema, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, List<PostgresColumn>>(StringComparer.Ordinal);
        await foreach (var row in QueryAsync(connection, ColumnsSql, schema, cancellationToken))
        {
            var expression = row.IsDBNull(4) ? null : row.GetString(4);
            var identity = row.GetChar(5) switch
            {
                'a' => PostgresIdentity.Always,
                'd' => PostgresIdentity.ByDefault,
                _ => PostgresIdentity.None,
            };
            var (defaultExpression, generationExpression, generatedKind) = RouteExpression(row.GetChar(6), expression);

            Bucket(result, row.GetString(0)).Add(new PostgresColumn(
                row.GetString(1),
                row.GetString(2),
                row.GetBoolean(3),
                Default: defaultExpression,
                identity,
                GeneratedAs: generationExpression,
                GeneratedKind: generatedKind,
                IdentityOptions: identity == PostgresIdentity.None || row.IsDBNull(7)
                    ? null
                    : IdentityOptions(
                        start: row.GetInt64(7), increment: row.GetInt64(8),
                        min: row.GetInt64(9), max: row.GetInt64(10),
                        cache: row.GetInt64(11), cycle: row.GetBoolean(12),
                        sequenceType: row.GetString(13)),
                DefaultIsVolatile: defaultExpression is not null && row.GetBoolean(14),
                Collation: row.IsDBNull(15) ? null : row.GetString(15)));
        }
        return result;
    }

    /// <summary>
    /// Decides what the one stored expression of a column is. The catalog keeps a
    /// column's DEFAULT and its generation expression in the same slot
    /// (<c>pg_attrdef</c>); <c>attgenerated</c> says which it is: <c>'s'</c> a stored
    /// generated column, <c>'v'</c> a virtual one (PostgreSQL 18, where virtual is
    /// what an unmarked <c>GENERATED ALWAYS AS</c> means), anything else — the empty
    /// character — a plain column, whose expression is a DEFAULT. Reading only
    /// <c>'s'</c> turned every virtual column's expression into a DEFAULT, and
    /// <c>DEFAULT (a * 2)</c> over another column is not SQL the engine accepts.
    /// </summary>
    internal static (string? Default, string? GeneratedAs, PostgresGeneratedKind Kind) RouteExpression(
        char attgenerated, string? expression) => attgenerated switch
    {
        's' => (null, expression, PostgresGeneratedKind.Stored),
        'v' => (null, expression, PostgresGeneratedKind.Virtual),
        _ => (expression, null, PostgresGeneratedKind.Stored),
    };

    /// <summary>
    /// Renders only the options that differ from what the engine would choose on
    /// its own, so the common identity column stays a clean one-liner. The
    /// defaults depend on the sequence's type and direction: ascending starts at
    /// MINVALUE (1), and MAXVALUE defaults to the type's own ceiling.
    /// </summary>
    internal static string? IdentityOptions(
        long start, long increment, long min, long max, long cache, bool cycle, string sequenceType)
    {
        var typeMax = sequenceType switch
        {
            "smallint" => (long)short.MaxValue,
            "integer" => int.MaxValue,
            _ => long.MaxValue,
        };
        var typeMin = sequenceType switch
        {
            "smallint" => (long)short.MinValue,
            "integer" => int.MinValue,
            _ => long.MinValue,
        };
        var (defaultMin, defaultMax) = increment > 0 ? (1L, typeMax) : (typeMin, -1L);
        var defaultStart = increment > 0 ? defaultMin : defaultMax;

        var options = new List<string>();
        if (increment != 1) options.Add($"INCREMENT BY {increment}");
        if (min != defaultMin) options.Add($"MINVALUE {min}");
        if (max != defaultMax) options.Add($"MAXVALUE {max}");
        if (start != defaultStart) options.Add($"START WITH {start}");
        if (cache != 1) options.Add($"CACHE {cache}");
        if (cycle) options.Add("CYCLE");

        return options.Count == 0 ? null : string.Join(" ", options);
    }

    private static async Task<Dictionary<string, List<PostgresConstraint>>> ReadConstraintsAsync(
        NpgsqlConnection connection, string schema, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, List<PostgresConstraint>>(StringComparer.Ordinal);
        await foreach (var row in QueryAsync(connection, ConstraintsSql, schema, cancellationToken))
        {
            Bucket(result, row.GetString(0)).Add(new PostgresConstraint(row.GetString(1), row.GetString(2), row.GetBoolean(3)));
        }
        return result;
    }

    private static async Task<(Dictionary<string, List<PostgresIndex>> Own, Dictionary<string, List<PostgresAttachedIndex>> Attached)> ReadIndexesAsync(
        NpgsqlConnection connection, string schema, bool unqualifyTable,
        CancellationToken cancellationToken)
    {
        var own = new Dictionary<string, List<PostgresIndex>>(StringComparer.Ordinal);
        var attached = new Dictionary<string, List<PostgresAttachedIndex>>(StringComparer.Ordinal);
        await foreach (var row in QueryAsync(connection, IndexesSql, schema, cancellationToken))
        {
            var definition = OnEveryPartition(row.GetString(2), row.GetString(3));
            if (unqualifyTable) definition = UnqualifyTable(definition, row.GetString(3), row.GetString(4));
            if (row.IsDBNull(6))
                Bucket(own, row.GetString(0)).Add(new PostgresIndex(row.GetString(1), definition, IsValid: row.GetBoolean(5)));
            else
                Bucket(attached, row.GetString(0)).Add(new PostgresAttachedIndex(row.GetString(1), definition, row.GetString(6)));
        }
        return (own, attached);
    }

    /// <summary>
    /// A partitioned table's index as it is declared. The engine renders it <c>ON ONLY</c>, the form pg_dump needs to
    /// attach the partitions' indexes one by one; run as it is, that makes an index no partition has.
    /// </summary>
    internal static string OnEveryPartition(string definition, string qualifiedTable)
    {
        var only = $" ON ONLY {qualifiedTable} ";
        var at = definition.IndexOf(only, StringComparison.Ordinal);
        return at < 0 ? definition : $"{definition[..at]} ON {qualifiedTable} {definition[(at + only.Length)..]}";
    }

    /// <summary>
    /// Removes the schema from the one place pg_get_indexdef puts it — the ON
    /// clause — leaving the table bare so a shadow-schema definition and a live
    /// one are the same text when they are the same index.
    ///
    /// The first occurrence is the ON clause in every statement this function
    /// produces, because the qualified name is rendered nowhere earlier. If a
    /// future rendering broke that, the two sides would stop matching and a plan
    /// would refuse to converge — visibly — rather than quietly equate two
    /// different indexes.
    /// </summary>
    private static string UnqualifyTable(string definition, string qualifiedTable, string bareTable)
    {
        var at = definition.IndexOf(qualifiedTable, StringComparison.Ordinal);
        return at < 0
            ? definition
            : string.Concat(
                definition.AsSpan(0, at), bareTable, definition.AsSpan(at + qualifiedTable.Length));
    }

    private static List<T> Bucket<T>(Dictionary<string, List<T>> map, string key)
        => map.TryGetValue(key, out var list) ? list : map[key] = [];

    private static async IAsyncEnumerable<NpgsqlDataReader> QueryAsync(
        NpgsqlConnection connection, string sql, string schema,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("schema", schema);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            yield return reader;
        }
    }
}
