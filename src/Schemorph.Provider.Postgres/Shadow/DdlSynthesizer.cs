using System.Text;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres.Shadow;

/// <summary>
/// Renders the ALTER/CREATE/DROP statements that carry the live schema to the
/// desired one — the layer ADR-0007 named the provider's most expensive
/// unknown, and the point where its §6-style withdrawal condition is tested:
/// synthesis is proven by applying its output and re-diffing to empty, never
/// by reading it.
///
/// Both snapshots come from comparison-mode reads, so embedded expression
/// texts reference same-schema objects UNQUALIFIED; the synthesized script
/// must therefore run with search_path set to the target schema (the executor
/// owns that), while the statements' own table names are always qualified.
///
/// Statement order mirrors the rewriter's dependency classes: constraint
/// drops release columns, tables exist before columns move, foreign keys come
/// after every non-FK constraint (their unique targets), drops of whole
/// tables come last. A partition that goes or gets another bound is detached before any
/// partition is attached or created, so a range can pass from one to another; a new one
/// is created when its parent's columns are what they will be.
/// </summary>
internal static class DdlSynthesizer
{
    /// <summary>
    /// One statement and the table it carries. Every statement belongs to exactly
    /// one table, which is what lets the caller check its own work: a change the
    /// comparison reported and synthesis produced no statement for is an internal
    /// disagreement, and the apply must not report it as done.
    /// <para>
    /// <c>LosesData</c> marks the one statement shape whose rows nothing
    /// recomputes: dropping a column the desired state no longer declares. It is set
    /// where that decision is made, from the model, so the column a generation
    /// expression re-creates (also a <c>DROP COLUMN</c> in the text) is not marked —
    /// its new values are the expression's output. The mark is what lets a gated drop
    /// withhold only itself instead of its whole table's change.
    /// </para>
    /// </summary>
    public sealed record Statement(string ObjectName, string Sql, bool LosesData = false, bool Online = false)
    {
        /// <summary>
        /// The lock this statement takes on a table that already exists, and the work proportional to its rows it
        /// does under that lock — set only when both hold (see <see cref="Classify"/>); null for a statement that
        /// only changes the catalog, runs after the commit, or acts on a table this plan creates.
        /// </summary>
        public HeldWork? Holds { get; init; }
    }

    /// <param name="Lock">The PostgreSQL lock mode, as the documentation names it.</param>
    /// <param name="Work">What it does to the rows while it holds it — "rewrites the table", "scans every row", "builds an index".</param>
    /// <param name="BlocksReads">Whether readers wait too (ACCESS EXCLUSIVE), or only writers.</param>
    /// <param name="Online">Whether the online stage (<c>--online</c>) moves this work out of the transaction.</param>
    public sealed record HeldWork(string Lock, string Work, bool BlocksReads, bool Online);

    /// <summary>
    /// <paramref name="online"/> plans the <c>online</c> stage (ADR-0009). Everything the apply's transaction
    /// cannot do well moves out of the transactional statements into trailing <see cref="Statement.Online"/>
    /// ones, for tables that already exist:
    /// <list type="bullet">
    /// <item>an index the plan builds (or rebuilds) is built <c>CONCURRENTLY</c>; a rebuilt one is dropped
    /// <c>CONCURRENTLY</c> right before its build, so the table is never held under the strong lock the plain
    /// forms take. A partitioned table's is built partition by partition (<see cref="PartitionedIndexBuild"/>);</item>
    /// <item>a CHECK or FOREIGN KEY the plan adds is added <c>NOT VALID</c> (a metadata-only change) and
    /// validated by an online statement, which scans under a weaker lock;</item>
    /// <item>a validation the live database still owes (<c>NOT VALID</c>, never validated) is an online
    /// statement instead of a transactional one.</item>
    /// </list>
    /// Left in the transaction, because moving them would be wrong or pointless: anything on a table this
    /// apply creates (it is empty), PRIMARY KEY / UNIQUE / EXCLUDE constraints (they have no <c>NOT VALID</c>
    /// form), a unique index a foreign key added in the same plan references (the key needs it to exist when
    /// it is added), and plain drops of what the desired state no longer declares. False — the default —
    /// produces exactly what this method always did.
    /// </summary>
    public static IReadOnlyList<Statement> Synthesize(
        string targetSchema, IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live, bool online = false)
    {
        var partitionedIndexes = new PartitionedIndexBuild(desired, live);
        (desired, live) = (partitionedIndexes.Desired, partitionedIndexes.Live);

        var constraintDrops = new List<Statement>();
        var detaches = new List<Statement>();
        var attaches = new List<Statement>();
        var partitionCreates = new List<(int Depth, Statement Statement)>();
        var indexDrops = new List<Statement>();
        var tableCreates = new List<Statement>();
        var columnChanges = new List<Statement>();
        var constraintAdds = new List<Statement>();
        var indexCreates = new List<Statement>();
        var foreignKeyAdds = new List<Statement>();
        // Null when the stage is not requested: the helpers below take "no online list" to mean
        // "do what you always did", which is what keeps the default path byte-for-byte unchanged.
        var onlineIndexes = online ? new List<Statement>() : null;
        var onlineValidations = online ? new List<Statement>() : null;

        var liveByName = live.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var desiredNames = desired.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var referencedByAddedKeys = online
            ? TablesReferencedByAddedForeignKeys(desired, liveByName)
            : new HashSet<string>(StringComparer.Ordinal);

        var desiredTree = new PartitionTree(desired);
        var liveTree = new PartitionTree(live);

        // Parents first: a change to a parent's column reaches its partitions, and what a partition says of its own is
        // said again after it.
        foreach (var want in desired.OrderBy(desiredTree.Depth))
        {
            var qualified = Qualified(targetSchema, want.Name);

            if (!liveByName.TryGetValue(want.Name, out var have))
            {
                var create = new Statement(want.Name, CreateTable(targetSchema, want));
                if (want.PartitionOf is null) tableCreates.Add(create);
                else partitionCreates.Add((desiredTree.Depth(want), create));
                foreach (var constraint in want.Constraints)
                {
                    AddConstraint(want, qualified, constraint, constraintAdds, foreignKeyAdds);
                }
                foreach (var index in want.Indexes)
                {
                    indexCreates.Add(CreateIndex(want, index));
                }
                continue;
            }

            if (want.PartitionOf is { } partition)
            {
                if (partition.Bound != have.PartitionOf?.Bound)
                {
                    detaches.Add(Detach(targetSchema, want.Name, partition.Parent));
                    attaches.Add(new Statement(want.Name,
                        $"ALTER TABLE {Qualified(targetSchema, partition.Parent)} ATTACH PARTITION {qualified} {partition.Bound};")
                        { Holds = Held.AttachScan });
                }
                SynthesizePartitionColumns(qualified, want, have, desiredTree, liveTree, columnChanges);
            }
            else
            {
                SynthesizeColumns(qualified, want, have, columnChanges);
            }
            SynthesizeConstraints(qualified, want, have, constraintDrops, constraintAdds, foreignKeyAdds, onlineValidations);
            SynthesizeIndexes(
                targetSchema, want with { Indexes = PartitionTree.OwnIndexes(desiredTree, liveTree, want, have) }, have, indexDrops, indexCreates, onlineIndexes,
                (index, replaces) => OnlineBuild(want, index, replaces),
                index => partitionedIndexes.DropStarted(targetSchema, desiredTree, want, index));
        }

        // What builds an index after the commit, the drop of the one it replaces included; null when it has to be built
        // inside the transaction: a unique index a foreign key added by the same plan points at, or a definition that is
        // not in the shape pg_get_indexdef produces (nothing is guessed - an unrecognised text stays exactly where it was).
        IReadOnlyList<Statement>? OnlineBuild(PostgresTable table, PostgresIndex index, bool replaces)
        {
            if (index.Definition.StartsWith(CreateUnique, StringComparison.Ordinal) && referencedByAddedKeys.Contains(table.Name)) return null;
            if (table.PartitionKey is not null)
                return partitionedIndexes.Build(targetSchema, desiredTree, liveTree, table, index, replaces);
            if (OnlineCreate(table, index) is not { } create) return null;
            return replaces
                ? [new Statement(table.Name, $"DROP INDEX CONCURRENTLY {Qualified(targetSchema, index.Name)};", Online: true), create]
                : [create];
        }

        // A partition whose parent stays is detached and then dropped: a foreign key that points at the parent has a part
        // of its own for each partition, and that part refuses the drop.
        var dropped = live.Where(t => !desiredNames.Contains(t.Name)).ToList();
        var leaving = dropped.Where(t => t.PartitionOf is { } of && desiredNames.Contains(of.Parent)).ToList();
        detaches.AddRange(leaving.Select(t => Detach(targetSchema, t.Name, t.PartitionOf!.Parent)));

        // The detach also refuses while a row points at the partition, so the keys of a table that is dropped go before it.
        var above = leaving.SelectMany(liveTree.Above).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        bool HoldsTheDetach(PostgresConstraint c) => IsForeignKey(c) && above.Contains(ReferencedTable(c.Definition) ?? "");
        constraintDrops.AddRange(dropped.SelectMany(t => t.Constraints.Where(HoldsTheDetach)
            .Select(c => DropConstraint(targetSchema, t.Name, c))));
        var tableDrops = DropTables(targetSchema,
            dropped.Select(t => t with { Constraints = [.. t.Constraints.Where(c => !HoldsTheDetach(c))] }).ToList(), liveTree);

        return Classify(
        [
            .. constraintDrops,
            .. indexDrops,
            .. LoggingChanges(targetSchema, desired, liveByName),
            .. detaches,
            .. attaches,
            .. tableCreates,
            .. columnChanges,
            .. partitionCreates.OrderBy(p => p.Depth).Select(p => p.Statement),
            .. constraintAdds,
            .. indexCreates,
            .. foreignKeyAdds,
            .. tableDrops,
            // After everything transactional: the order they run in. Builds before validations, so a
            // validation never waits behind a build it does not depend on being slower.
            .. (IEnumerable<Statement>?)onlineIndexes ?? [],
            .. (IEnumerable<Statement>?)onlineValidations ?? [],
        ], liveByName.Keys.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// The tables that become unlogged, then the ones that become logged. A logged table cannot have a foreign key to an
    /// unlogged one at any moment, so on the way out the table that holds a key goes first, and on the way back the one it
    /// points at. The keys the database holds decide: the ones the plan adds come later.
    /// </summary>
    private static IEnumerable<Statement> LoggingChanges(
        string targetSchema, IReadOnlyList<PostgresTable> desired, Dictionary<string, PostgresTable> liveByName)
    {
        var left = desired.Where(t => liveByName.TryGetValue(t.Name, out var have) && t.Unlogged != have.Unlogged)
            .OrderByDescending(t => t.Unlogged).ToList();
        bool PointsAt(PostgresTable from, PostgresTable to)
            => from != to && liveByName[from.Name].Constraints.Any(c => IsForeignKey(c) && ReferencedTable(c.Definition) == to.Name);

        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(t => !left.Any(other => other.Unlogged == t.Unlogged
                && (t.Unlogged ? PointsAt(other, t) : PointsAt(t, other)))) ?? left[0];
            left.Remove(next);
            yield return new Statement(next.Name,
                $"ALTER TABLE {Qualified(targetSchema, next.Name)} SET {(next.Unlogged ? "UNLOGGED" : "LOGGED")};") { Holds = Held.Rewrite };
        }
    }

    /// <summary>
    /// The drops, each table after its partitions and after the ones whose foreign keys point at it (a key to a
    /// partitioned table points at its partitions too). Where keys run in a circle no order works, so the keys among the
    /// tables left are dropped first.
    /// </summary>
    private static IReadOnlyList<Statement> DropTables(
        string targetSchema, IReadOnlyList<PostgresTable> dropped, PartitionTree tree)
    {
        var statements = new List<Statement>();
        var left = dropped.ToList();
        var keysDropped = false;

        bool GoesBefore(PostgresTable first, PostgresTable then)
            => first != then && (first.PartitionOf?.Parent == then.Name
                || !keysDropped && first.Constraints.Any(c => IsForeignKey(c) && ReferencedTable(c.Definition) is { } target
                    && (target == then.Name || tree.Above(then).Any(above => above.Name == target))));

        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(table => !left.Any(other => GoesBefore(other, table)));
            if (next is null)
            {
                statements.AddRange(left.SelectMany(table => table.Constraints
                    .Where(c => IsForeignKey(c) && left.Any(other => ReferencedTable(c.Definition) == other.Name))
                    .Select(c => DropConstraint(targetSchema, table.Name, c))));
                keysDropped = true;
                continue;
            }
            left.Remove(next);
            statements.Add(new Statement(next.Name, $"DROP TABLE {Qualified(targetSchema, next.Name)};"));
        }
        return statements;
    }

    private static Statement DropConstraint(string targetSchema, string table, PostgresConstraint constraint)
        => new(table, $"ALTER TABLE {Qualified(targetSchema, table)} DROP CONSTRAINT {DesiredStateRenderer.Quote(constraint.Name)};");

    private static Statement Detach(string targetSchema, string partition, string parent)
        => new(partition, $"ALTER TABLE {Qualified(targetSchema, parent)} DETACH PARTITION {Qualified(targetSchema, partition)};");

    /// <summary>
    /// Keeps the lock-and-work mark (<see cref="Statement.Holds"/>) only where it describes what a busy table goes
    /// through: a transactional statement on a table that already exists. Each mark is set where the statement is
    /// written (<see cref="Held"/>) — this synthesizer knows what kind each statement is when it writes it, so the
    /// script is never read back. A statement on a table this plan creates holds its lock over no rows.
    /// </summary>
    private static IReadOnlyList<Statement> Classify(IReadOnlyList<Statement> statements, IReadOnlySet<string> existing)
        => statements.Select(s => s.Holds is not null && (s.Online || !existing.Contains(s.ObjectName))
            ? s with { Holds = null }
            : s).ToList();

    /// <summary>
    /// The lock-and-work marks the statements here carry (PostgreSQL documentation: «Explicit Locking», ALTER TABLE,
    /// CREATE INDEX).
    /// </summary>
    private static class Held
    {
        public static readonly HeldWork TypeChange = new(
            "ACCESS EXCLUSIVE", "rewrites the table unless the types are binary-compatible", BlocksReads: true, Online: false);
        public static readonly HeldWork CollationChange = new(
            "ACCESS EXCLUSIVE", "rebuilds the indexes that hold the column", BlocksReads: true, Online: false);
        public static readonly HeldWork Rewrite = new("ACCESS EXCLUSIVE", "rewrites the table", BlocksReads: true, Online: false);
        public static readonly HeldWork NotNullScan = new("ACCESS EXCLUSIVE", "scans every row", BlocksReads: true, Online: false);
        public static readonly HeldWork CheckScan = new("ACCESS EXCLUSIVE", "scans every row", BlocksReads: true, Online: true);
        public static readonly HeldWork ForeignKeyScan = new("SHARE ROW EXCLUSIVE", "scans every row", BlocksReads: false, Online: true);
        public static readonly HeldWork KeyIndex = new("ACCESS EXCLUSIVE", "builds an index", BlocksReads: true, Online: false);
        public static readonly HeldWork AttachScan = new("ACCESS EXCLUSIVE", "scans every row", BlocksReads: true, Online: false);
        public static readonly HeldWork Index = new("SHARE", "builds an index", BlocksReads: false, Online: true);

        /// <summary>The mark of adding <paramref name="constraint"/> as written (not <c>NOT VALID</c>).</summary>
        public static HeldWork? Of(PostgresConstraint constraint)
        {
            var d = constraint.Definition;
            if (d.EndsWith(" NOT VALID", StringComparison.Ordinal)) return null;
            if (d.StartsWith("CHECK", StringComparison.Ordinal)) return CheckScan;
            if (d.StartsWith("FOREIGN KEY", StringComparison.Ordinal)) return ForeignKeyScan;
            if (d.StartsWith("PRIMARY KEY", StringComparison.Ordinal) || d.StartsWith("UNIQUE", StringComparison.Ordinal)
                || d.StartsWith("EXCLUDE", StringComparison.Ordinal)) return KeyIndex;
            return null;
        }

        /// <summary>
        /// Adding <paramref name="column"/>: a rewrite when each existing row needs a value of its own — a stored generated
        /// column computes every row, a volatile default (<c>gen_random_uuid()</c>, <c>clock_timestamp()</c>) and an identity
        /// fill every row. Any other default is kept in the catalog and costs nothing.
        /// </summary>
        public static HeldWork? OfAdded(PostgresColumn column)
            => (column.GeneratedAs is not null && column.GeneratedKind == PostgresGeneratedKind.Stored)
               || column.DefaultIsVolatile
               || column.Identity != PostgresIdentity.None
                ? Rewrite
                : null;
    }

    /// <summary>
    /// The tables a foreign key this plan adds points at. A unique index on one of them cannot be built
    /// after the commit when the key is added inside it: the key needs a unique index (or constraint) on
    /// the referenced columns to exist at the moment it is added, <c>NOT VALID</c> or not. The check is by
    /// table, not by column — it errs toward keeping an index in the transaction, which is always safe.
    /// </summary>
    private static HashSet<string> TablesReferencedByAddedForeignKeys(
        IReadOnlyList<PostgresTable> desired, Dictionary<string, PostgresTable> liveByName)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var want in desired)
        {
            liveByName.TryGetValue(want.Name, out var have);
            var haveByName = have?.Constraints.ToDictionary(c => c.Name, StringComparer.Ordinal);
            foreach (var constraint in want.Constraints)
            {
                if (!IsForeignKey(constraint)) continue;
                var unchanged = haveByName is not null
                    && haveByName.TryGetValue(constraint.Name, out var existing)
                    && existing == constraint;
                if (unchanged) continue;
                if (ReferencedTable(constraint.Definition) is { } table) referenced.Add(table);
            }
        }
        return referenced;
    }

    private static bool IsForeignKey(PostgresConstraint constraint)
        => constraint.Definition.StartsWith("FOREIGN KEY", StringComparison.Ordinal);

    /// <summary>
    /// The table a foreign key definition points at, from the engine's canonical text
    /// (<c>FOREIGN KEY (a) REFERENCES tbl(b)</c>; comparison-mode text leaves a same-schema table
    /// unqualified). Null when the text is not in that shape, or the table is qualified with another
    /// schema — which no index of ours can serve.
    /// </summary>
    internal static string? ReferencedTable(string foreignKeyDefinition)
    {
        const string marker = "REFERENCES ";
        var at = foreignKeyDefinition.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var i = at + marker.Length;
        if (i >= foreignKeyDefinition.Length) return null;

        string name;
        if (foreignKeyDefinition[i] == '"')
        {
            var sb = new StringBuilder();
            i++;
            while (i < foreignKeyDefinition.Length)
            {
                if (foreignKeyDefinition[i] == '"')
                {
                    if (i + 1 < foreignKeyDefinition.Length && foreignKeyDefinition[i + 1] == '"')
                    {
                        sb.Append('"');
                        i += 2;
                        continue;
                    }
                    i++;
                    break;
                }
                sb.Append(foreignKeyDefinition[i++]);
            }
            name = sb.ToString();
        }
        else
        {
            var start = i;
            while (i < foreignKeyDefinition.Length && foreignKeyDefinition[i] is not ('(' or ' ' or '.')) i++;
            name = foreignKeyDefinition[start..i];
        }

        // A dot after the identifier means it was a schema qualifier, not the table.
        if (i < foreignKeyDefinition.Length && foreignKeyDefinition[i] == '.') return null;
        return name.Length == 0 ? null : name;
    }

    private static void SynthesizeColumns(
        string qualified, PostgresTable want, PostgresTable have, List<Statement> statements)
    {
        var haveByName = have.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var wantNames = want.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        void Add(string sql, HeldWork? held = null) => statements.Add(new Statement(want.Name, sql) { Holds = held });

        foreach (var column in want.Columns)
        {
            if (!haveByName.TryGetValue(column.Name, out var existing))
            {
                Add($"ALTER TABLE {qualified} ADD COLUMN {DesiredStateRenderer.RenderColumn(column)};", Held.OfAdded(column));
                continue;
            }
            if (column == existing) continue;

            var name = DesiredStateRenderer.Quote(column.Name);

            // The two directions of a generation-expression change are not
            // symmetric, so they cannot share one statement.
            //
            // Dropping the expression keeps every value: the engine turns the
            // column into an ordinary one in place. Rebuilding it instead would
            // discard data — and unlike a generated column's contents, those
            // values are no longer derivable afterwards, because the expression
            // that produced them is precisely what the desired state removed.
            //
            // Gaining or changing an expression has no in-place form on the
            // supported baseline (no SET EXPRESSION before PostgreSQL 17), so the
            // column is dropped and added. That is honest: the new values are the
            // expression's output by definition. The same goes for the same
            // expression kept the other way (stored <-> virtual): there is no
            // in-place conversion, and the values are derivable either way.
            if (column.GeneratedAs != existing.GeneratedAs
                || column.GeneratedAs is not null && column.GeneratedKind != existing.GeneratedKind)
            {
                if (column.GeneratedAs is null)
                {
                    Add($"ALTER TABLE {qualified} ALTER COLUMN {name} DROP EXPRESSION;");
                    // Fall through: a type, default or NOT NULL difference on the
                    // same column still needs its own statement.
                }
                else
                {
                    Add($"ALTER TABLE {qualified} DROP COLUMN {name};");
                    Add($"ALTER TABLE {qualified} ADD COLUMN {DesiredStateRenderer.RenderColumn(column)};", Held.OfAdded(column));
                    continue;
                }
            }

            if (column.TypeClause != existing.TypeClause)
            {
                // The collation goes with the type in one statement; left out, it is the type's default again.
                // No USING clause: where the engine cannot cast, its own error
                // is the honest outcome, not a guessed conversion.
                Add($"ALTER TABLE {qualified} ALTER COLUMN {name} TYPE {column.TypeClause};",
                    column.DataType != existing.DataType ? Held.TypeChange : Held.CollationChange);
            }
            if (column.Default != existing.Default)
            {
                Add(column.Default is null
                    ? $"ALTER TABLE {qualified} ALTER COLUMN {name} DROP DEFAULT;"
                    : $"ALTER TABLE {qualified} ALTER COLUMN {name} SET DEFAULT {column.Default};");
            }
            if (column.NotNull != existing.NotNull)
            {
                if (column.NotNull) Add($"ALTER TABLE {qualified} ALTER COLUMN {name} SET NOT NULL;", Held.NotNullScan);
                else Add($"ALTER TABLE {qualified} ALTER COLUMN {name} DROP NOT NULL;");
            }
            if (column.Identity != existing.Identity || column.IdentityOptions != existing.IdentityOptions)
            {
                if (existing.Identity != PostgresIdentity.None)
                {
                    Add($"ALTER TABLE {qualified} ALTER COLUMN {name} DROP IDENTITY;");
                }
                if (column.Identity != PostgresIdentity.None)
                {
                    Add(
                        $"ALTER TABLE {qualified} ALTER COLUMN {name} ADD{DesiredStateRenderer.IdentityClause(column)};");
                }
            }
        }

        foreach (var column in have.Columns)
        {
            if (!wantNames.Contains(column.Name))
            {
                statements.Add(new Statement(want.Name,
                    $"ALTER TABLE {qualified} DROP COLUMN {DesiredStateRenderer.Quote(column.Name)};",
                    LosesData: true));
            }
        }
    }

    /// <summary>
    /// What a partition says of its own about its parent's columns: a default, a NOT NULL. Altering the parent's column
    /// writes the parent's answer over it, so a column changed above is said again here — carried by the table whose
    /// change made it necessary, because nothing about the partition itself is different.
    /// </summary>
    private static void SynthesizePartitionColumns(
        string qualified, PostgresTable want, PostgresTable have,
        PartitionTree desired, PartitionTree live, List<Statement> statements)
    {
        var root = desired.Root(want);
        foreach (var name in want.Columns.Concat(have.Columns).Select(c => c.Name).Distinct(StringComparer.Ordinal))
        {
            if (PartitionTree.ColumnOf(root, name) is null) continue;   // dropped with the parent's
            var wanted = PartitionTree.ColumnOf(want, name);
            var existing = PartitionTree.ColumnOf(have, name);
            var own = wanted?.Default != existing?.Default || wanted?.NotNull != existing?.NotNull;
            var changedAbove = PartitionTree.ChangedAbove(desired, live, want, name);
            if (!own && (changedAbove is null || wanted is null)) continue;

            var alter = $"ALTER TABLE {qualified} ALTER COLUMN {DesiredStateRenderer.Quote(name)}";
            void Add(string change, HeldWork? held = null)
                => statements.Add(new Statement(own ? want.Name : changedAbove!.Name, $"{alter} {change};") { Holds = held });

            if (wanted?.Default is not null || existing?.Default is not null)
            {
                Add(desired.DefaultOf(want, name) is { } expression ? $"SET DEFAULT {expression}" : "DROP DEFAULT");
            }
            if (wanted is { NotNull: true } || existing is { NotNull: true })
            {
                if (desired.IsNotNull(want, name)) Add("SET NOT NULL", live.IsNotNull(have, name) ? null : Held.NotNullScan);
                else Add("DROP NOT NULL");
            }
        }
    }

    private static void SynthesizeConstraints(
        string qualified, PostgresTable want, PostgresTable have,
        List<Statement> drops, List<Statement> adds, List<Statement> foreignKeyAdds,
        List<Statement>? onlineValidations)
    {
        var haveByName = have.Constraints.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var wantByName = want.Constraints.ToDictionary(c => c.Name, StringComparer.Ordinal);

        foreach (var constraint in have.Constraints)
        {
            var replaced = wantByName.TryGetValue(constraint.Name, out var target)
                && target != constraint
                && !AwaitsValidation(target, constraint);
            if (replaced || !wantByName.ContainsKey(constraint.Name))
            {
                drops.Add(new Statement(want.Name,
                    $"ALTER TABLE {qualified} DROP CONSTRAINT {DesiredStateRenderer.Quote(constraint.Name)};"));
            }
        }

        foreach (var constraint in want.Constraints)
        {
            var exists = haveByName.TryGetValue(constraint.Name, out var existing);
            if (exists && existing == constraint) continue;

            if (exists && AwaitsValidation(constraint, existing!))
            {
                // Only the validation is missing: the constraint is in place and enforced for new
                // rows. Dropping and re-adding it would redo the add under the stronger lock and
                // lose the constraint's identity; VALIDATE CONSTRAINT checks the existing rows only.
                // With the online stage, the scan is the part that moves out of the transaction.
                var validate = new Statement(want.Name,
                    $"ALTER TABLE {qualified} VALIDATE CONSTRAINT {DesiredStateRenderer.Quote(constraint.Name)};",
                    Online: onlineValidations is not null);
                if (onlineValidations is not null) onlineValidations.Add(validate);
                else (IsForeignKey(constraint) ? foreignKeyAdds : adds).Add(validate);
                continue;
            }

            AddConstraint(want, qualified, constraint, adds, foreignKeyAdds, onlineValidations);
        }
    }

    /// <summary>
    /// The live constraint is the declared one, added <c>NOT VALID</c> and never validated.
    /// <c>pg_get_constraintdef</c> ends such a definition with <c>NOT VALID</c> and is otherwise
    /// identical, which is how it is recognized without a parser.
    /// </summary>
    private static bool AwaitsValidation(PostgresConstraint wanted, PostgresConstraint live)
        => live.IsKept && live.Definition == wanted.Definition + " NOT VALID";

    /// <summary>
    /// Indexes have no ALTER that changes what they index, so a definition
    /// difference is a drop and a create — and a rename is one too, because the
    /// name is part of what the desired state declares and nothing carries the
    /// old index's identity to the new one.
    ///
    /// Nothing is emitted for a table the desired state no longer declares: its
    /// indexes go with the DROP TABLE, and naming them again would drop what is
    /// already gone.
    /// </summary>
    private static void SynthesizeIndexes(
        string targetSchema, PostgresTable want, PostgresTable have,
        List<Statement> drops, List<Statement> creates,
        List<Statement>? onlineIndexes, Func<PostgresIndex, bool, IReadOnlyList<Statement>?> onlineBuild,
        Func<PostgresIndex, IEnumerable<Statement>> dropStarted)
    {
        var haveByName = have.Indexes.ToDictionary(i => i.Name, StringComparer.Ordinal);
        var wantByName = want.Indexes.ToDictionary(i => i.Name, StringComparer.Ordinal);

        // Dropping and building both happen after the commit, so no strong lock is taken on the table and a failed apply
        // of the first stages leaves the old index untouched.
        var builtOnline = new HashSet<string>(StringComparer.Ordinal);
        foreach (var index in want.Indexes)
        {
            var replaces = haveByName.TryGetValue(index.Name, out var existing);
            if (existing == index) continue;

            if (onlineIndexes is not null && onlineBuild(index, replaces) is { } build)
            {
                onlineIndexes.AddRange(build);
                builtOnline.Add(index.Name);
            }
            else
            {
                drops.AddRange(dropStarted(index));
                creates.Add(CreateIndex(want, index));
            }
        }

        foreach (var index in have.Indexes)
        {
            // An invalid index (a failed concurrent build) is rebuilt: the engine ignores it, so
            // keeping it would leave the declared index missing while the schema reads as in sync.
            if (wantByName.GetValueOrDefault(index.Name) == index || builtOnline.Contains(index.Name)) continue;
            drops.Add(new Statement(want.Name, $"DROP INDEX {Qualified(targetSchema, index.Name)};"));
        }
    }

    private const string CreateUnique = "CREATE UNIQUE INDEX ";

    /// <summary>The concurrent form of an index's <c>CREATE INDEX</c>; null for a text that is not one.</summary>
    private static Statement? OnlineCreate(PostgresTable table, PostgresIndex index)
    {
        var definition = index.Definition.TrimEnd(';', ' ', '\r', '\n');
        foreach (var create in (string[])[CreateUnique, "CREATE INDEX "])
        {
            if (definition.StartsWith(create, StringComparison.Ordinal))
                return new Statement(table.Name, $"{create}CONCURRENTLY {definition[create.Length..]};", Online: true);
        }
        return null;
    }

    // The definition is the engine's own CREATE INDEX with the schema removed
    // from its ON clause, so it lands in the target schema by the search_path
    // the executor sets — the same contract the constraint definitions run under.
    private static Statement CreateIndex(PostgresTable table, PostgresIndex index)
        => new(table.Name, $"{index.Definition.TrimEnd(';', ' ', '\r', '\n')};") { Holds = Held.Index };

    /// <summary>The mark on a partitioned table, whose foreign keys have no online form.</summary>
    private static HeldWork? InPlace(PostgresTable table, HeldWork? held)
        => table.PartitionKey is not null && held == Held.ForeignKeyScan ? held with { Online = false } : held;

    private static void AddConstraint(
        PostgresTable table, string qualified, PostgresConstraint constraint,
        List<Statement> adds, List<Statement> foreignKeyAdds, List<Statement>? onlineValidations = null)
    {
        var target = IsForeignKey(constraint) ? foreignKeyAdds : adds;
        var name = DesiredStateRenderer.Quote(constraint.Name);

        // With the online stage, a CHECK or FOREIGN KEY on a table that already exists is added NOT VALID -
        // enforced for new rows at once, a metadata-only change - and its existing rows are validated after
        // the commit. PRIMARY KEY, UNIQUE and EXCLUDE have no NOT VALID form and stay as they are, and so does a
        // partitioned table's foreign key.
        if (onlineValidations is not null && !(IsForeignKey(constraint) && table.PartitionKey is not null)
            && (IsForeignKey(constraint) || constraint.Definition.StartsWith("CHECK", StringComparison.Ordinal))
            && !constraint.Definition.EndsWith(" NOT VALID", StringComparison.Ordinal))
        {
            target.Add(new Statement(table.Name,
                $"ALTER TABLE {qualified} ADD CONSTRAINT {name} {constraint.Definition} NOT VALID;"));
            onlineValidations.Add(new Statement(table.Name,
                $"ALTER TABLE {qualified} VALIDATE CONSTRAINT {name};", Online: true));
            return;
        }

        target.Add(new Statement(table.Name,
            $"ALTER TABLE {qualified} ADD CONSTRAINT {name} {constraint.Definition};") { Holds = InPlace(table, Held.Of(constraint)) });
    }

    private static string CreateTable(string targetSchema, PostgresTable table)
    {
        var sql = new StringBuilder(table.Unlogged ? "CREATE UNLOGGED TABLE " : "CREATE TABLE ").Append(Qualified(targetSchema, table.Name));
        var partitionBy = table.PartitionKey is null ? "" : $" PARTITION BY {table.PartitionKey}";
        if (table.PartitionOf is { } partition)
        {
            sql.Append(" PARTITION OF ").Append(Qualified(targetSchema, partition.Parent));
            if (table.Columns.Count > 0)
                sql.Append(" (").AppendJoin(", ", table.Columns.Select(DesiredStateRenderer.RenderPartitionColumn)).Append(')');
            return sql.Append(' ').Append(partition.Bound).Append(partitionBy).Append(';').ToString();
        }

        sql.Append(" (");
        for (var i = 0; i < table.Columns.Count; i++)
        {
            if (i > 0) sql.Append(", ");
            sql.Append(DesiredStateRenderer.RenderColumn(table.Columns[i]));
        }
        return sql.Append(')').Append(partitionBy).Append(';').ToString();
    }

    internal static string Qualified(string schema, string table)
        => $"{DesiredStateRenderer.Quote(schema)}.{DesiredStateRenderer.Quote(table)}";
}
