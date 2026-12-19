namespace Schemorph.Provider.Postgres.Shadow;

/// <summary>
/// The partitioned tables of one snapshot. A partition carries only what differs from its parent
/// (<see cref="PostgresTable.PartitionOf"/>), so what a column of it is takes the tables above it to say.
/// </summary>
internal sealed class PartitionTree(IReadOnlyList<PostgresTable> tables)
{
    private readonly Dictionary<string, PostgresTable> _byName = tables.ToDictionary(t => t.Name, StringComparer.Ordinal);

    public PostgresTable? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The tables above <paramref name="table"/>, nearest first; empty for a table that is no partition.</summary>
    public IEnumerable<PostgresTable> Above(PostgresTable table)
    {
        for (var at = ParentOf(table); at is not null; at = ParentOf(at)) yield return at;
    }

    /// <summary>The partitions of <paramref name="table"/> itself.</summary>
    public IEnumerable<PostgresTable> Children(PostgresTable table)
        => tables.Where(t => t.PartitionOf?.Parent == table.Name).OrderBy(t => t.Name, StringComparer.Ordinal);

    /// <summary>The partitions of <paramref name="table"/>, and theirs.</summary>
    public IEnumerable<PostgresTable> Below(PostgresTable table)
        => Children(table).SelectMany(t => Below(t).Prepend(t));

    public int Depth(PostgresTable table) => Above(table).Count();

    /// <summary>The table that has the columns: the top of the tree, or the table itself when it is no partition.</summary>
    public PostgresTable Root(PostgresTable table) => Above(table).LastOrDefault() ?? table;

    /// <summary>The default a column of <paramref name="table"/> has, its own or the nearest one above; null for none.</summary>
    public string? DefaultOf(PostgresTable table, string column)
    {
        foreach (var at in Above(table).Prepend(table))
        {
            if (ColumnOf(at, column)?.Default is { } expression) return expression == "NULL" ? null : expression;
        }
        return null;
    }

    public bool IsNotNull(PostgresTable table, string column)
        => Above(table).Prepend(table).Any(at => ColumnOf(at, column) is { NotNull: true });

    public static PostgresColumn? ColumnOf(PostgresTable table, string column)
        => table.Columns.FirstOrDefault(c => c.Name == column);

    private PostgresTable? ParentOf(PostgresTable table)
        => table.PartitionOf is { } partition ? Find(partition.Parent) : null;

    /// <summary>
    /// The columns a partition says something about, as both sides of a comparison can be held against each other: the
    /// type is the parent's, and a column the desired tree no longer has goes with the parent's.
    /// </summary>
    public static IReadOnlyList<PostgresColumn> Own(PostgresTable partition, PostgresTable desiredRoot)
        => [.. partition.Columns
            .Where(c => desiredRoot.PartitionOf is not null || ColumnOf(desiredRoot, c.Name) is not null)
            .Select(c => c with { DataType = "" })
            .OrderBy(c => c.Name, StringComparer.Ordinal)];

    /// <summary>
    /// The indexes <paramref name="want"/> declares that the database has to have of its own. One it has already, attached
    /// to an index of the parent's that stays, is there: the parent's took it over when it was built.
    /// </summary>
    public static IReadOnlyList<PostgresIndex> OwnIndexes(PartitionTree desired, PartitionTree live, PostgresTable want, PostgresTable have)
    {
        if (have.AttachedIndexes.Count == 0) return want.Indexes;
        var kept = live.Root(have).Indexes.Intersect(desired.Root(want).Indexes).Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        return [.. want.Indexes.Where(i => !have.AttachedIndexes.Any(a =>
            a.Name == i.Name && a.Definition == i.Definition && kept.Contains(a.Of)))];
    }

    /// <summary>The nearest table above <paramref name="want"/> whose change to <paramref name="column"/> reaches it.</summary>
    public static PostgresTable? ChangedAbove(PartitionTree desired, PartitionTree live, PostgresTable want, string column)
        => desired.Above(want).FirstOrDefault(above =>
            live.Find(above.Name) is { } have && ColumnOf(above, column) != ColumnOf(have, column));

    /// <summary>Why <paramref name="want"/> cannot be made out of <paramref name="have"/> in place; null when it can.</summary>
    public static string? NoWayFrom(PartitionTree desired, PartitionTree live, PostgresTable want, PostgresTable have)
    {
        if (want.PartitionKey != have.PartitionKey) return "partitioned differently";
        if (want.PartitionOf?.Parent != have.PartitionOf?.Parent) return "a partition of another table, or of none";
        if (want.PartitionOf is null) return null;

        var generated = want.Columns.Concat(have.Columns).Where(c => c.GeneratedAs is not null)
            .Select(c => c.Name).Distinct(StringComparer.Ordinal)
            .Any(name => ColumnOf(want, name)?.GeneratedAs != ColumnOf(have, name)?.GeneratedAs
                || ChangedAbove(desired, live, want, name) is not null);
        return generated ? "a generation expression of the partition's own" : null;
    }
}
