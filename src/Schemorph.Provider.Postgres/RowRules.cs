using System.Text.RegularExpressions;
using Npgsql;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// The rules a comparison would have the engine check against rows that are already there, and the queries that count the
/// rows breaking them. A definition is the engine's own text, so names in it resolve by the search path.
/// </summary>
internal static partial class RowRules
{
    public static IReadOnlyList<RowRule> Of(
        string schema, IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live)
    {
        var liveByName = live.ToDictionary(t => t.Name, StringComparer.Ordinal);
        return desired
            .Where(t => liveByName.ContainsKey(t.Name))
            .SelectMany(t => t.Constraints
                .Where(c => !liveByName[t.Name].Constraints.Contains(c))
                .Select(c => Of(schema, t.Name, c)))
            .OfType<RowRule>()
            .ToList();
    }

    /// <summary>Null for a constraint the engine does not check rows against: another kind, or one declared unchecked.</summary>
    internal static RowRule? Of(string schema, string table, PostgresConstraint constraint)
    {
        var target = $"{DesiredStateRenderer.Quote(schema)}.{DesiredStateRenderer.Quote(table)}";
        var definition = constraint.Definition;
        if (definition.EndsWith(" NOT VALID", StringComparison.Ordinal) || definition.EndsWith(" NOT ENFORCED", StringComparison.Ordinal))
            return null;

        if (definition.StartsWith("CHECK ", StringComparison.Ordinal))
        {
            const string NoInherit = " NO INHERIT";
            var own = definition.EndsWith(NoInherit, StringComparison.Ordinal);
            var condition = definition["CHECK ".Length..^(own ? NoInherit.Length : 0)];
            // UNKNOWN satisfies a CHECK, and NOT (UNKNOWN) does not select the row.
            return new RowRule(table, constraint.Name, RowRuleKind.Check,
                $"SELECT count(*) FROM {(own ? "ONLY " : "")}{target} WHERE NOT {condition}");
        }
        if (!definition.StartsWith("FOREIGN KEY ", StringComparison.Ordinal)) return null;

        if (ForeignKey().Match(definition) is not { Success: true } key)
        {
            return new RowRule(table, constraint.Name, RowRuleKind.ForeignKey, null, "The key has a form this check does not read.");
        }
        var columns = key.Groups["column"].Captures.Select(c => c.Value).ToList();
        var referenced = key.Groups["key"].Captures.Select(c => c.Value).ToList();
        // MATCH FULL lets a row through only when all of its columns are null, and refuses one with some of them null.
        var given = string.Join(key.Groups["full"].Success ? " OR " : " AND ", columns.Select(c => $"c.{c} IS NOT NULL"));
        var match = string.Join(" AND ", columns.Zip(referenced, (c, p) => $"p.{p} = c.{c}"));
        return new RowRule(table, constraint.Name, RowRuleKind.ForeignKey,
            $"SELECT count(*) FROM {target} AS c WHERE ({given}) AND NOT EXISTS (SELECT 1 FROM {key.Groups["parent"].Value} AS p WHERE {match})");
    }

    /// <summary>
    /// Counts in a read-only transaction that is rolled back, so a function a CHECK calls can change nothing; through
    /// <paramref name="session"/> when there is one, to see the rows as the pre-stage scripts leave them.
    /// </summary>
    public static async Task<IReadOnlyList<RowCheck>> CountAsync(
        string connectionString, string schema, IReadOnlyList<RowRule> rules, IApplySession? session, CancellationToken cancellationToken)
    {
        var counted = new List<RowCheck>();
        await using var read = await PostgresReadConnection.OpenAsync(PostgresCommandTimeout.ForWork(connectionString), session, cancellationToken);
        await read.SetSearchPathAsync(cancellationToken, schema);
        foreach (var rule in rules)
        {
            var (violations, reason) = ((long?)null, rule.Reason);
            if (rule.CountSql is { } sql)
            {
                (violations, reason) = await read.ProbeAsync(async transaction =>
                {
                    try
                    {
                        await using var command = new NpgsqlCommand("SET TRANSACTION READ ONLY", read.Connection, transaction);
                        await command.ExecuteNonQueryAsync(cancellationToken);
                        command.CommandText = sql;
                        return ((long?)await command.ExecuteScalarAsync(cancellationToken), (string?)null);
                    }
                    catch (PostgresException ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        return (null, $"{ex.SqlState}: {ex.MessageText}");
                    }
                }, cancellationToken);
            }
            counted.Add(new RowCheck(rule.ObjectName, rule.Constraint, rule.Kind, violations, rule.CountSql, reason));
        }
        return counted;
    }

    private const string Name = """(?:"(?:[^"]|"")+"|[^\s",().]+)""";

    [GeneratedRegex($"""^FOREIGN KEY \((?<column>{Name})(?:, (?<column>{Name}))*\) REFERENCES (?<parent>{Name}(?:\.{Name})?)\((?<key>{Name})(?:, (?<key>{Name}))*\)(?<full> MATCH FULL)?(?: |$)""",
        RegexOptions.CultureInvariant)]
    private static partial Regex ForeignKey();
}
