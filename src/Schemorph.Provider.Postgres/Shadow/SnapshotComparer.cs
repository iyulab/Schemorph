using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres.Shadow;

/// <summary>
/// Compares two single-schema snapshots — the shadow (desired state, applied)
/// against the live schema — into Schemorph's raw-change vocabulary. Pure:
/// both sides were already read in comparison mode
/// (<see cref="CatalogReader.ReadTablesAsync"/> with normalization), so every
/// text here is the engine's canonical rendering with same-schema references
/// unqualified, and equality is honest equality.
///
/// An index difference is a change to the table it is on, not a change of its
/// own. That is the first provider's shape — its plan folds an index addition
/// into the table's entry — and the contract is required to read the same on
/// both databases.
/// </summary>
internal static class SnapshotComparer
{
    public static IReadOnlyList<RawChange> Compare(
        IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live)
    {
        // What an online build left on the partitions of an index that is still to come is not a difference of theirs.
        var started = new PartitionedIndexBuild(desired, live);
        (desired, live) = (started.Desired, started.Live);

        var changes = new List<RawChange>();
        var liveByName = live.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var (tree, liveTree) = (new PartitionTree(desired), new PartitionTree(live));
        var desiredNames = desired.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var want in desired)
        {
            if (!liveByName.TryGetValue(want.Name, out var have))
            {
                changes.Add(new RawChange("Add", "Table", want.Name));
                continue;
            }

            if (want.Unlogged != have.Unlogged || want.PartitionKey != have.PartitionKey || want.PartitionOf != have.PartitionOf
                || !(want.PartitionOf is null || have.PartitionOf is null
                    ? ColumnsEqual(want, have)
                    : PartitionTree.Own(want, tree.Root(want)).SequenceEqual(PartitionTree.Own(have, tree.Root(want))))
                || !ConstraintsEqual(want, have) 
                || !IndexesEqual(PartitionTree.OwnIndexes(tree, liveTree, want, have), have.Indexes))
            {
                changes.Add(new RawChange("Change", "Table", want.Name));
            }
        }

        foreach (var have in live)
        {
            if (!desiredNames.Contains(have.Name))
            {
                changes.Add(new RawChange("Delete", "Table", have.Name));
            }
        }

        return changes;
    }

    /// <summary>
    /// Tables where a column present on both sides has a different definition
    /// — the signal P3's redefine invalidation needs
    /// (<c>Schemorph.Core.Redefine.RedefineRunner.WithInvalidations</c>): a view or function
    /// selecting a retyped column keeps the same file text while its meaning
    /// goes stale, so a checksum over that text cannot see it. Column
    /// additions and removals are deliberately excluded, mirroring the SQL
    /// Server provider's own criterion — they leave an explicitly-projected
    /// dependent object's meaning intact, and treating every additive column
    /// as an invalidation would redefine the world on the most common change
    /// there is.
    /// </summary>
    public static IReadOnlyList<string> TablesWithColumnChanges(
        IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live)
    {
        var liveByName = live.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var changed = new List<string>();
        var desiredTree = new PartitionTree(desired);
        var liveTree = new PartitionTree(live);

        foreach (var table in desired)
        {
            if (!liveByName.TryGetValue(table.Name, out var have)) continue;
            // A partition's columns are the ones of the table at the top.
            var want = desiredTree.Root(table);
            have = liveTree.Root(have);

            var haveColumns = have.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
            var anyColumnChanged = want.Columns.Any(c =>
                haveColumns.TryGetValue(c.Name, out var existing) && c != existing);

            if (anyColumnChanged) changed.Add(table.Name);
        }

        return changed;
    }

    // Records compare by value, and no member's catalog order is part of a
    // table's identity: this comparison asks whether the two schemas mean the
    // same thing, and both sides are read in the engine's own order (columns by
    // attnum, constraints/indexes name-sorted), which is a reading artifact.
    // Sorting here makes the answer independent of it.

    // Column order specifically is NOT state. This is the project-wide policy —
    // "Schemorph diffs state, not ordinal position" — that the SQL Server
    // provider states as `IgnoreColumnOrder`; ordinal position is neither
    // declared in a model nor reachable by an ALTER. A column added to an
    // existing table lands last whatever the desired state says, so honoring
    // the difference plans a change no statement can carry out: the plan never
    // empties, and the apply has nothing to run. Where such a difference is
    // material (a positional `INSERT`, `SELECT *`), the remedy is naming the
    // columns, not rebuilding the table.
    private static bool ColumnsEqual(PostgresTable a, PostgresTable b)
        => a.Columns.OrderBy(c => c.Name, StringComparer.Ordinal)
            .SequenceEqual(b.Columns.OrderBy(c => c.Name, StringComparer.Ordinal));

    private static bool ConstraintsEqual(PostgresTable a, PostgresTable b)
        => a.Constraints.OrderBy(c => c.Name, StringComparer.Ordinal)
            .SequenceEqual(b.Constraints.OrderBy(c => c.Name, StringComparer.Ordinal));

    // The whole definition, exactly as constraints are compared: the reader has
    // already removed the one qualifier that differs between the two schemas, so
    // what remains distinguishes everything the engine distinguishes — sort
    // direction, NULLS placement, operator class, collation, INCLUDE columns and
    // predicate alike. A projection over columns cannot do that, and reporting
    // two such indexes as equal is drift the tool would never plan away.
    private static bool IndexesEqual(IReadOnlyList<PostgresIndex> a, IReadOnlyList<PostgresIndex> b)
        => a.OrderBy(i => i.Name, StringComparer.Ordinal)
            .SequenceEqual(b.OrderBy(i => i.Name, StringComparer.Ordinal));
}
