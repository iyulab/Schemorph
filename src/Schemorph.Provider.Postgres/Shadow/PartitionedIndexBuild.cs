using System.Security.Cryptography;
using System.Text;
using Statement = Schemorph.Provider.Postgres.Shadow.DdlSynthesizer.Statement;

namespace Schemorph.Provider.Postgres.Shadow;

/// <summary>
/// The online build of a partitioned table's index. The engine has no concurrent form for it, so the index of each
/// partition is built <c>CONCURRENTLY</c> first, under a name of its own, and one short transaction then makes the
/// parent's index and attaches them: nothing reads a row in it, and no invalid parent index is ever seen.
/// <para>
/// A run that stops before that transaction leaves indexes on partitions that no file declares. Their names say what they
/// are for (<see cref="NameOn"/>), so the next comparison takes them for the work already done, not for a difference.
/// </para>
/// </summary>
internal sealed class PartitionedIndexBuild
{
    private readonly Dictionary<string, List<PostgresIndex>> _started = new(StringComparer.Ordinal);
    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);

    /// <summary>Both sides of the comparison without the indexes an earlier build left.</summary>
    public IReadOnlyList<PostgresTable> Desired { get; }

    public IReadOnlyList<PostgresTable> Live { get; }

    public PartitionedIndexBuild(IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live)
    {
        var (wanted, existing) = (new PartitionTree(desired), new PartitionTree(live));
        foreach (var table in desired.Where(t => t.PartitionKey is not null))
        {
            if (existing.Find(table.Name) is not { PartitionKey: not null } have) continue;
            foreach (var index in PartitionTree.OwnIndexes(wanted, existing, table, have).Except(have.Indexes))
            {
                foreach (var partition in wanted.Below(table))
                {
                    var name = NameOn(partition.Name, index);
                    if (existing.Find(partition.Name)?.Indexes.FirstOrDefault(i => i.Name == name) is not { } started) continue;
                    if (!_started.TryGetValue(partition.Name, out var list)) _started[partition.Name] = list = [];
                    list.Add(started);
                }
            }
        }
        Desired = Without(desired);
        Live = Without(live);
    }

    private IReadOnlyList<PostgresTable> Without(IReadOnlyList<PostgresTable> tables)
        => _started.Count == 0 ? tables : [.. tables.Select(t => _started.TryGetValue(t.Name, out var started)
            ? t with { Indexes = [.. t.Indexes.Where(i => !started.Exists(s => s.Name == i.Name))] } : t)];

    /// <summary>
    /// The drops of what an earlier online build of <paramref name="index"/> left, for a plan that builds it in the
    /// transaction after all.
    /// </summary>
    public IEnumerable<Statement> DropStarted(string schema, PartitionTree desired, PostgresTable table, PostgresIndex index)
        => table.PartitionKey is null ? [] : desired.Below(table)
            .Where(p => Started(p, index) is not null)
            .Select(p => new Statement(table.Name, $"DROP INDEX {DdlSynthesizer.Qualified(schema, NameOn(p.Name, index))};"));

    /// <summary>
    /// The statements that build <paramref name="index"/> of the partitioned <paramref name="table"/>, in the order they
    /// run; null when it has to be built inside the transaction. <paramref name="replaces"/>: an index of that name is
    /// there, and goes in the transaction that brings the new one.
    /// </summary>
    public IReadOnlyList<Statement>? Build(
        string schema, PartitionTree desired, PartitionTree live, PostgresTable table, PostgresIndex index, bool replaces)
    {
        if (Parse(table.Name, index) is not { } shape) return null;

        var builds = new List<string>();
        var last = new List<string>();
        if (replaces) last.Add($"DROP INDEX {DdlSynthesizer.Qualified(schema, index.Name)};");
        last.Add(shape.Create(index.Name, table.Name, " ONLY"));
        if (!Attach(table, index.Name)) return null;

        return [.. builds.Select(sql => new Statement(table.Name, sql, Online: true)),
            new Statement(table.Name, $"BEGIN;\n{string.Join('\n', last)}\nCOMMIT;", Online: true)];

        bool Attach(PostgresTable parent, string parentIndex)
        {
            foreach (var partition in desired.Children(parent))
            {
                var have = live.Find(partition.Name);
                var name = partition.Indexes.FirstOrDefault(i =>
                    (have is null || have.Indexes.Contains(i)) && Parse(partition.Name, i) == shape && _taken.Add(i.Name))?.Name;
                var own = name is not null;
                name ??= NameOn(partition.Name, index);
                var attach = $"ALTER INDEX {DdlSynthesizer.Qualified(schema, parentIndex)} ATTACH PARTITION {DdlSynthesizer.Qualified(schema, name)};";
                if (own)
                {
                    last.Add(attach);
                    continue;
                }
                // The name is in use by a part of the index that is replaced, which goes only after the builds.
                if (replaces && have?.AttachedIndexes.Any(a => a.Name == name) == true) return false;

                if (partition.PartitionKey is not null)
                {
                    last.Add(shape.Create(name, partition.Name, " ONLY"));
                    last.Add(attach);
                    if (!Attach(partition, name)) return false;
                    continue;
                }

                var started = Started(partition, index);
                if (started is { IsValid: false })
                    builds.Add($"DROP INDEX CONCURRENTLY {DdlSynthesizer.Qualified(schema, name)};");
                if (started is not { IsValid: true })
                    builds.Add(shape.Create(name, partition.Name, "", " CONCURRENTLY"));
                last.Add(attach);
            }
            return true;
        }
    }

    private PostgresIndex? Started(PostgresTable partition, PostgresIndex index)
        => _started.GetValueOrDefault(partition.Name)?.Find(i => i.Name == NameOn(partition.Name, index));

    /// <summary>
    /// The name of a partition's part of an index: readable, within the engine's 63 bytes, and another one for another
    /// definition — so an index left by a build of what the file said before is never taken for a part of this one.
    /// </summary>
    internal static string NameOn(string partition, PostgresIndex index)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{partition}\n{index.Name}\n{index.Definition}")))[..8];
        var readable = $"{partition}_{index.Name}";
        while (Encoding.UTF8.GetByteCount(readable) > 63 - 9)
            readable = readable[..^(char.IsLowSurrogate(readable[^1]) ? 2 : 1)];
        return $"{readable}_{hash}";
    }

    /// <summary>What an index is, whatever it and its table are called. Nothing is guessed: a text of another form is null.</summary>
    private static Shape? Parse(string table, PostgresIndex index)
    {
        foreach (var unique in (bool[])[false, true])
        foreach (var name in (string[])[DesiredStateRenderer.Quote(index.Name), index.Name])
        foreach (var on in (string[])[DesiredStateRenderer.Quote(table), table])
        {
            var start = $"CREATE {(unique ? "UNIQUE " : "")}INDEX {name} ON {on} ";
            if (index.Definition.StartsWith(start, StringComparison.Ordinal))
                return new Shape(unique, index.Definition[start.Length..].TrimEnd(';', ' ', '\r', '\n'));
        }
        return null;
    }

    private sealed record Shape(bool Unique, string Rest)
    {
        public string Create(string name, string table, string only, string concurrently = "")
            => $"CREATE {(Unique ? "UNIQUE " : "")}INDEX{concurrently} {DesiredStateRenderer.Quote(name)} ON{only} {DesiredStateRenderer.Quote(table)} {Rest};";
    }
}
