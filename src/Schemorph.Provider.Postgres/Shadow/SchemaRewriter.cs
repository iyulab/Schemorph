using Google.Protobuf;
using Google.Protobuf.Reflection;
using PgSqlParser;

namespace Schemorph.Provider.Postgres.Shadow;

/// <summary>
/// Retargets desired-state DDL into the shadow schema by rewriting the parse
/// tree, never the text (ADR-0007 addendum). String substitution was refuted
/// by measurement — <c>pg_get_indexdef</c> renders fold-safe qualifiers
/// unquoted, so a textual rewrite misses them and the statement lands in the
/// source schema.
///
/// The walk is generic over the protobuf AST so statement coverage does not
/// depend on us enumerating statement types: every <c>schemaname</c> field is
/// a schema by construction, and the identifier lists that carry a qualifier
/// as their first element (<c>TypeName.names</c>, <c>FuncCall.funcname</c>,
/// three-part <c>ColumnRef.fields</c>, <c>ObjectWithArgs.objname</c>) are
/// rewritten by node type — a bare <c>String</c> node whose value happens to
/// equal the schema name (a column called like the schema) is never touched.
///
/// Deparse output is executed against the scratch schema only and is never
/// compared as text — both comparison sides are read back from
/// <c>pg_catalog</c> — so deparse formatting costs nothing here. Verbatim
/// remains the rule where text is the artifact.
/// </summary>
internal static class SchemaRewriter
{
    /// <summary>
    /// Parse <paramref name="sql"/>, retarget every reference to
    /// <paramref name="sourceSchema"/> onto <paramref name="shadowSchema"/>,
    /// and render the result. References to other schemas pass through
    /// untouched (cross-schema scope is a later slice, per ADR-0007).
    /// </summary>
    /// <exception cref="SchemaRewriteException">The text is not valid PostgreSQL.</exception>
    public static string Retarget(string sql, string sourceSchema, string shadowSchema)
        => RetargetSet([sql], sourceSchema, shadowSchema);

    /// <summary>
    /// Retarget the <em>table references</em> of a query body — a view's
    /// SELECT — in place, so it can be probed inside the shadow. This is a
    /// narrower rewrite than the DDL walk, on purpose: only a
    /// <c>RangeVar</c> (or three-part column reference) qualified to
    /// <paramref name="sourceSchema"/> moves to the shadow. An unqualified
    /// <c>RangeVar</c> is left alone, because in a query it may name a CTE
    /// rather than a table — the probe connection's search_path resolves a
    /// bare table into the shadow anyway. Type qualifiers are left alone: the
    /// desired state declares no types, so they keep resolving in the source
    /// schema. A function qualified to the source schema moves only when it is
    /// one of <paramref name="routinesInShadow"/> — a routine the caller has
    /// created in the shadow in its desired shape (a new function, or one whose
    /// arguments change, does not exist in the source schema yet); any other
    /// keeps resolving in the source schema, as it will when apply runs. No
    /// target-schema validation here: that check exists because a
    /// mis-qualified CREATE TABLE would execute for real, and this caller
    /// executes inside a rolled-back transaction.
    /// </summary>
    public static void RetargetQueryReferences(
        ParseResult parsed, string sourceSchema, string shadowSchema, IReadOnlySet<string>? routinesInShadow = null)
        => Walk(parsed, sourceSchema, shadowSchema, queryBody: true, routinesInShadow);

    /// <summary>
    /// Retarget a whole desired-state set and put its statements into a
    /// dependency-safe order: tables first, then non-FK constraints, then
    /// foreign keys, then indexes. Desired-state files carry no reliable
    /// order of their own — the first live corpus applied its files
    /// alphabetically and the FK arrived before the table it references.
    /// The classes mirror pg_dump's pre-data/post-data split; ordering
    /// *within* a class is preserved. A cross-table FK declared inline in a
    /// later CREATE TABLE is ordered by those references; tables that reference
    /// each other in a cycle cannot be ordered, so the foreign keys that close
    /// the cycle are taken out of their CREATE TABLE and added after all the
    /// tables exist (see <see cref="OrderCreatesByInlineForeignKeys"/>).
    /// </summary>
    /// <param name="routinesInShadow">The functions the caller created in the shadow before the tables: a
    /// call to one of them qualified to <paramref name="sourceSchema"/> moves to the shadow with the table.</param>
    public static string RetargetSet(
        IReadOnlyList<string> sqlTexts, string sourceSchema, string shadowSchema,
        IReadOnlySet<string>? routinesInShadow = null)
    {
        var combined = new ParseResult();
        foreach (var sql in sqlTexts)
        {
            var parsed = Parser.Parse(sql);
            if (parsed.Error is not null || parsed.Value is null)
            {
                throw new SchemaRewriteException(
                    parsed.Error?.Message ?? "The parser returned no tree.",
                    parsed.Error?.CursorPos ?? 0);
            }
            ValidatePrimaryTargetSchema(parsed.Value, sourceSchema);
            RefuseParentsElsewhere(parsed.Value, sourceSchema);
            Walk(parsed.Value, sourceSchema, shadowSchema, queryBody: false, routinesInShadow);
            combined.Version = parsed.Value.Version;
            combined.Stmts.AddRange(parsed.Value.Stmts);
        }

        foreach (var statement in combined.Stmts)
        {
            if (statement.Stmt?.CreateSchemaStmt is not { } createSchema) continue;

            // The target schema's own CREATE SCHEMA is legitimate model content
            // ("schemas" capability line); the scratch schema already exists, so
            // it becomes idempotent. Any OTHER schema would be created for real
            // by a shadow apply — outside the sandbox — so it is refused.
            if (createSchema.Schemaname == shadowSchema)
            {
                createSchema.IfNotExists = true;
            }
            else
            {
                throw new SchemaRewriteException(
                    $"CREATE SCHEMA {createSchema.Schemaname}: only the target schema's own " +
                    "CREATE SCHEMA belongs to this slice (cross-schema DDL is a later slice).", 0);
            }
        }

        var ordered = combined.Stmts.OrderBy(OrderClass).ToList();   // OrderBy is stable
        ordered = OrderCreatesByInlineForeignKeys(ordered);
        ordered = OrderParentIndexesFirst(ordered);
        combined.Stmts.Clear();
        combined.Stmts.AddRange(ordered);

        var deparsed = Parser.Deparse(combined);
        if (deparsed.Error is not null || deparsed.Value is null)
        {
            throw new SchemaRewriteException(
                $"Deparse failed after rewriting: {deparsed.Error?.Message}", 0);
        }
        return deparsed.Value;
    }

    /// <summary>
    /// Refuse a statement whose own target — the table a CREATE TABLE declares,
    /// the table an ALTER TABLE modifies, the table an index is built ON — is
    /// schema-qualified to something other than <paramref name="source"/>.
    ///
    /// This is deliberately narrower than "every schema-bearing field": a FK's
    /// <c>REFERENCES other.table</c> is a genuine cross-schema reference and
    /// stays pass-through (<see cref="Walk"/>'s documented behavior, pinned by
    /// <c>References_to_other_schemas_pass_through_untouched</c>). A
    /// statement's own target is different — it is not a reference, it is what
    /// gets created. Left unqualified, <see cref="Walk"/> already retargets it
    /// (single-schema model DDL is target-relative). Qualified to
    /// <paramref name="source"/>, it retargets the same way. Qualified to
    /// anything else, <see cref="Walk"/>'s pass-through rule would leave it
    /// exactly as written — and unlike a reference, that text is itself a
    /// CREATE/ALTER/INDEX statement that <see cref="ShadowSchema.ApplyAsync"/>
    /// then executes against the real target connection. There is no sandbox
    /// bug that produces a false <c>diff</c> quite like this one: the shadow
    /// schema stays empty (nothing landed there), so both comparison sides read
    /// empty and diff reports no changes — while the desired-state's tables
    /// silently exist for real, outside the shadow's own DROP-on-dispose reach.
    /// This happens whenever the connection's resolved schema (search_path,
    /// default "public") disagrees with the schema baked into the desired-state
    /// SQL — a configuration mismatch, not a rare parser edge. Refusing loudly
    /// here is strictly better than the alternative of silently retargeting to
    /// <paramref name="source"/> too: retargeting would hide from the operator
    /// that their desired-state and their connection disagree about which
    /// schema they mean, which is exactly the kind of silent guess this slice's
    /// design (single-schema, target-relative-when-unqualified) refuses to make.
    /// </summary>
    private static void ValidatePrimaryTargetSchema(ParseResult parsed, string source)
    {
        foreach (var statement in parsed.Stmts)
        {
            var (kind, relation) = statement.Stmt switch
            {
                { CreateStmt.Relation: { } r } => ("CREATE TABLE", r),
                { IndexStmt.Relation: { } r } => ("CREATE INDEX", r),
                { AlterTableStmt.Relation: { } r } => ("ALTER TABLE", r),
                _ => (null, null),
            };
            if (relation is null) continue;
            if (relation.Schemaname.Length == 0 || relation.Schemaname == source) continue;

            throw new SchemaRewriteException(
                $"{kind} \"{relation.Relname}\" is schema-qualified to \"{relation.Schemaname}\", " +
                $"but the connection resolves the target schema as \"{source}\" (from the " +
                "connection string's search_path). A desired-state statement's own target must " +
                "match the connection's schema, or be left unqualified — this is refused rather " +
                "than silently applied, because applying it would run for real against " +
                $"\"{relation.Schemaname}\" instead of staying inside the comparison sandbox.", 0);
        }
    }

    private static int OrderClass(RawStmt statement) => statement.Stmt switch
    {
        { CreateStmt: not null } => 0,
        { AlterTableStmt: { } alter } when alter.Cmds.Any(IsForeignKeyAdd) => 2,
        { IndexStmt: not null } => 3,
        _ => 1,
    };

    /// <summary>
    /// An index of a parent takes over an index of a partition that is there already and fits. Built first it finds none,
    /// so what a partition declares reads as its own whatever the order of the files.
    /// </summary>
    private static List<RawStmt> OrderParentIndexesFirst(List<RawStmt> statements)
    {
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var create in statements.Where(s => s.Stmt?.CreateStmt is not null))
            foreach (var parent in PartitionedParents(create)) parents[create.Stmt.CreateStmt.Relation.Relname] = parent;
        if (parents.Count == 0) return statements;

        int Depth(string table)
        {
            var depth = 0;
            while (depth <= parents.Count && parents.TryGetValue(table, out var parent)) (table, depth) = (parent, depth + 1);
            return depth;
        }
        return [.. statements.OrderBy(OrderClass)
            .ThenBy(s => s.Stmt?.IndexStmt is { } index ? Depth(index.Relation.Relname) : 0)];
    }

    private static bool IsForeignKeyAdd(Node command)
        => command.AlterTableCmd?.Def?.Constraint?.Contype == ConstrType.ConstrForeign;

    /// <summary>
    /// Statement-class ordering is not enough for the most common file shape:
    /// a CREATE TABLE with its FOREIGN KEY declared INLINE references a table
    /// that must already exist. The creates are therefore topologically sorted
    /// by those inline references (self-references are fine; a reference to a
    /// table this set does not create is left to the engine).
    ///
    /// Tables that reference each other (A -> B -> A) have no order in which
    /// both inline keys can be created. The keys that close such a cycle — the
    /// back edges of the depth-first walk — are taken out of their CREATE TABLE
    /// and re-added as <c>ALTER TABLE ... ADD FOREIGN KEY</c>, which the class
    /// ordering then places after every table. The desired state the user wrote
    /// is not changed and the constraint ends up identical: an unnamed key gets
    /// the same generated name either way, and a named one keeps its name. This
    /// is only the shadow's construction order — both comparison sides are read
    /// back from the catalog, so the shadow ends up with the same keys the
    /// user's text declares.
    /// </summary>
    private static List<RawStmt> OrderCreatesByInlineForeignKeys(List<RawStmt> statements)
    {
        var creates = statements.Where(s => s.Stmt?.CreateStmt is not null).ToList();
        if (creates.Count <= 1) return statements;

        var byName = creates.ToDictionary(s => s.Stmt.CreateStmt.Relation.Relname, StringComparer.Ordinal);
        var sorted = new List<RawStmt>();
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var cycleClosing = new List<(RawStmt Create, string Target)>();

        // A partition can only be created after its parent, so a key that points at a partition is never what decides
        // an order: those are added after all the tables, and no cycle can be left that only a partition could break.
        var partitions = creates.Where(s => PartitionedParents(s).Any())
            .Select(s => s.Stmt.CreateStmt.Relation.Relname).ToHashSet(StringComparer.Ordinal);
        var late = creates
            .SelectMany(s => InlineForeignKeyTargets(s).Where(partitions.Contains).Distinct().ToList()
                .SelectMany(target => ExtractForeignKeys(s.Stmt.CreateStmt, target)))
            .ToList();

        void Visit(RawStmt statement)
        {
            var name = statement.Stmt.CreateStmt.Relation.Relname;
            if (done.Contains(name)) return;
            visiting.Add(name);
            foreach (var referenced in PartitionedParents(statement).Concat(InlineForeignKeyTargets(statement)))
            {
                if (referenced == name || !byName.TryGetValue(referenced, out var dependency)) continue;
                if (visiting.Contains(referenced))
                {
                    cycleClosing.Add((statement, referenced));   // a back edge: the table it points at is still being placed
                    continue;
                }
                Visit(dependency);
            }
            visiting.Remove(name);
            done.Add(name);
            sorted.Add(statement);
        }

        foreach (var create in creates) Visit(create);

        // Splice the sorted creates back over the original create positions;
        // everything else keeps its place.
        var queue = new Queue<RawStmt>(sorted);
        var result = statements.Select(s => s.Stmt?.CreateStmt is null ? s : queue.Dequeue()).ToList();
        result.AddRange(late);
        if (cycleClosing.Count == 0) return result.OrderBy(OrderClass).ToList();

        foreach (var (create, target) in cycleClosing)
            result.AddRange(ExtractForeignKeys(create.Stmt.CreateStmt, target));
        return result.OrderBy(OrderClass).ToList();   // OrderBy is stable: the new keys follow the existing ones in their class
    }

    /// <summary>
    /// Remove every inline foreign key of <paramref name="create"/> that points at <paramref name="target"/> and return the
    /// <c>ALTER TABLE ... ADD FOREIGN KEY</c> statements that re-add them. A column-level <c>REFERENCES</c> carries no column list
    /// of its own, so the owning column becomes the key's column; the key's name is kept as written (none means the engine
    /// generates it, as it does for the inline form).
    /// </summary>
    private static List<RawStmt> ExtractForeignKeys(CreateStmt create, string target)
    {
        var extracted = new List<RawStmt>();

        // Table-level: FOREIGN KEY (...) REFERENCES target (...)
        foreach (var element in create.TableElts.ToList())
        {
            if (element.Constraint is { Contype: ConstrType.ConstrForeign } constraint && constraint.Pktable?.Relname == target)
            {
                create.TableElts.Remove(element);
                extracted.Add(AddForeignKeyStatement(create, constraint.Clone()));
            }
        }

        // Column-level: "col" type REFERENCES target (...)
        foreach (var element in create.TableElts)
        {
            if (element.ColumnDef is not { } column) continue;
            foreach (var node in column.Constraints.ToList())
            {
                if (node.Constraint is not { Contype: ConstrType.ConstrForeign } constraint || constraint.Pktable?.Relname != target) continue;
                column.Constraints.Remove(node);
                var key = constraint.Clone();
                if (key.FkAttrs.Count == 0)
                    key.FkAttrs.Add(new Node { String = new PgSqlParser.String { Sval = column.Colname } });
                extracted.Add(AddForeignKeyStatement(create, key));
            }
        }
        return extracted;
    }

    private static RawStmt AddForeignKeyStatement(CreateStmt create, Constraint key)
    {
        // A statement the parser itself produced, so every field the deparser expects is already in its shape.
        var template = Parser.Parse("ALTER TABLE t ADD FOREIGN KEY (a) REFERENCES r (b);").Value!.Stmts[0];
        var alter = template.Stmt.AlterTableStmt;
        alter.Relation = create.Relation.Clone();
        alter.Cmds[0].AlterTableCmd.Def = new Node { Constraint = key };
        return template;
    }

    /// <summary>
    /// A partition whose parent is in another schema would be created in the shadow as a child of the real parent: while the
    /// comparison runs the parent routes rows into it, and they go when the shadow is dropped. Refused before anything is executed.
    /// </summary>
    private static void RefuseParentsElsewhere(ParseResult parsed, string sourceSchema)
    {
        foreach (var statement in parsed.Stmts)
        {
            if (statement.Stmt?.CreateStmt is not { Partbound: not null } create) continue;
            var elsewhere = create.InhRelations.Select(parent => parent.RangeVar)
                .FirstOrDefault(parent => parent.Schemaname.Length > 0 && parent.Schemaname != sourceSchema);
            if (elsewhere is null) continue;

            var child = DesiredStateRenderer.Quote(create.Relation.Relname);
            var parentName = $"{DesiredStateRenderer.Quote(elsewhere.Schemaname)}.{DesiredStateRenderer.Quote(elsewhere.Relname)}";
            throw PostgresProvider.Unsupported($"a partition whose parent is in another schema ({child} of {parentName})");
        }
    }

    private static IEnumerable<string> PartitionedParents(RawStmt statement)
        => statement.Stmt.CreateStmt is { Partbound: not null } create
            ? create.InhRelations.Select(parent => parent.RangeVar.Relname)
            : [];

    private static IEnumerable<string> InlineForeignKeyTargets(RawStmt statement)
        => CollectForeignKeyTables(statement).Distinct(StringComparer.Ordinal);

    private static IEnumerable<string> CollectForeignKeyTables(IMessage message)
    {
        if (message.Descriptor.Name == "Constraint")
        {
            var constraint = (Constraint)message;
            if (constraint.Contype == ConstrType.ConstrForeign && constraint.Pktable is not null)
            {
                yield return constraint.Pktable.Relname;
            }
        }

        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            if (field.FieldType != FieldType.Message) continue;
            var value = field.Accessor.GetValue(message);
            if (field.IsRepeated)
            {
                foreach (var item in ((System.Collections.IEnumerable)value).OfType<IMessage>())
                {
                    foreach (var name in CollectForeignKeyTables(item)) yield return name;
                }
            }
            else if (value is IMessage child)
            {
                foreach (var name in CollectForeignKeyTables(child)) yield return name;
            }
        }
    }

    // Node types whose first list element is a schema qualifier when the list
    // has more than one part. Keyed by (message type, field name) so a String
    // that merely *looks* like the schema is never rewritten.
    private static readonly (string Message, string Field)[] QualifiedNameLists =
    {
        ("TypeName", "names"),
        ("FuncCall", "funcname"),
        ("ObjectWithArgs", "objname"),
        ("ColumnRef", "fields"),
    };

    private static void Walk(
        IMessage message, string source, string shadow, bool queryBody = false,
        IReadOnlySet<string>? routinesInShadow = null)
    {
        var typeName = message.Descriptor.Name;

        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            var value = field.Accessor.GetValue(message);

            if (field.FieldType == FieldType.String)
            {
                // Every field the grammar calls "schemaname" is a schema
                // reference by construction (RangeVar, and with it every
                // table/index/ALTER target and FK pktable). An UNQUALIFIED
                // RangeVar in single-schema model DDL is target-relative —
                // left alone it would land wherever the connection's
                // search_path points, which is precisely not the sandbox.
                // In a query body it may instead be a CTE name, so there it
                // stays bare (see RetargetQueryReferences).
                if (field.Name == "schemaname"
                    && ((string)value == source
                        || (!queryBody && typeName == "RangeVar" && (string)value == "")))
                {
                    field.Accessor.SetValue(message, shadow);
                }
                continue;
            }

            if (field.FieldType != FieldType.Message) continue;

            if (field.IsRepeated)
            {
                var items = ((System.Collections.IEnumerable)value).OfType<IMessage>().ToList();

                if (QualifiedNameLists.Contains((typeName, field.Name))
                    && IsQualified(items, field.Name, typeName)
                    && Retargets(typeName, items, queryBody, routinesInShadow))
                {
                    RewriteFirstString(items[0], source, shadow);
                }

                foreach (var item in items) Walk(item, source, shadow, queryBody, routinesInShadow);
            }
            else if (value is IMessage child)
            {
                Walk(child, source, shadow, queryBody, routinesInShadow);
            }
        }
    }

    /// <summary>
    /// Whether a qualified name moves into the shadow. It moves only when what it names is there:
    /// a column reference's table (the desired tables are), a function the caller materialized in
    /// the shadow (<paramref name="routinesInShadow"/>), and in table DDL the remaining qualified
    /// lists. A type never moves — the desired state declares no types, so a type qualified to the
    /// source schema is one that exists there (an extension's, say) and must keep resolving there,
    /// as it will when apply runs. A function call in a table's DDL stays too unless the caller put
    /// that function in the shadow before the tables (<see cref="ShadowSchema.ApplyAsync"/> does, for
    /// the declared functions it could create there).
    /// </summary>
    private static bool Retargets(
        string typeName, IReadOnlyList<IMessage> items, bool queryBody, IReadOnlySet<string>? routinesInShadow)
        => typeName switch
        {
            "ColumnRef" => true,
            "TypeName" => false,
            "FuncCall" => routinesInShadow is not null && LastName(items) is { } name && routinesInShadow.Contains(name),
            _ => !queryBody,
        };

    private static string? LastName(IReadOnlyList<IMessage> items)
    {
        var current = items[^1];
        while (true)
        {
            if (current.Descriptor.Name == "String")
            {
                return current.Descriptor.Fields.InDeclarationOrder()
                    .FirstOrDefault(f => f.Name == "sval")?.Accessor.GetValue(current) as string;
            }
            var inner = current.Descriptor.Fields.InDeclarationOrder()
                .Where(f => f.FieldType == FieldType.Message && !f.IsRepeated)
                .Select(f => f.Accessor.GetValue(current))
                .OfType<IMessage>()
                .FirstOrDefault();
            if (inner is null) return null;
            current = inner;
        }
    }

    /// <summary>
    /// Does this identifier list start with a schema qualifier? Two-part type
    /// and function names are schema-qualified; a ColumnRef needs three parts
    /// (<c>schema.table.column</c>) before its head is a schema.
    /// </summary>
    private static bool IsQualified(IReadOnlyList<IMessage> items, string fieldName, string typeName)
        => typeName == "ColumnRef" ? items.Count >= 3 : items.Count >= 2;

    private static void RewriteFirstString(IMessage node, string source, string shadow)
    {
        // Identifier list elements arrive as Node { String { sval } } wrappers;
        // descend to the String message and rewrite its sval.
        var current = node;
        while (true)
        {
            if (current.Descriptor.Name == "String")
            {
                var sval = current.Descriptor.Fields.InDeclarationOrder()
                    .FirstOrDefault(f => f.Name == "sval");
                if (sval is not null && (string)sval.Accessor.GetValue(current) == source)
                {
                    sval.Accessor.SetValue(current, shadow);
                }
                return;
            }

            var inner = current.Descriptor.Fields.InDeclarationOrder()
                .Where(f => f.FieldType == FieldType.Message && !f.IsRepeated)
                .Select(f => f.Accessor.GetValue(current))
                .OfType<IMessage>()
                .FirstOrDefault();
            if (inner is null) return;
            current = inner;
        }
    }
}

/// <summary>The desired-state text could not be parsed or re-rendered.</summary>
internal sealed class SchemaRewriteException(string message, int cursorPosition)
    : Exception(message)
{
    /// <summary>1-based character position from the parser, 0 when unknown.</summary>
    public int CursorPosition { get; } = cursorPosition;
}
