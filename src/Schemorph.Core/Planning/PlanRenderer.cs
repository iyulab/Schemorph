using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Schemorph.Core.Planning;

/// <summary>
/// Renders a plan. The JSON form is the primary contract (versioned via
/// <see cref="Plan.FormatVersion"/>); the text form is a rendering of it,
/// never the other way around (design principle §3).
/// </summary>
public static class PlanRenderer
{
    /// <summary>
    /// The serializer settings of the plan contract (camelCase names and enum values). Every surface that embeds
    /// <see cref="ToJsonModel"/> in a larger document serializes that document with these, so the embedded plan is the
    /// same text <see cref="ToJson"/> writes; a surface may change only the indentation.
    /// </summary>
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        WriteIndented = true,
    };

    /// <summary>
    /// The single serializable shape of a plan (docs/plan-format.md; the version is
    /// <see cref="Plan.CurrentFormatVersion"/>) — every surface that embeds a plan
    /// (diff output, apply envelope) serializes THIS model, so the contract cannot
    /// drift between commands. Each change
    /// carries an <c>actions</c> *list* (Terraform's convention): today every list
    /// has one verb, but composite operations (e.g. a rebuild = drop + create)
    /// become expressible without a breaking change.
    /// </summary>
    public static object ToJsonModel(Plan plan) => new
    {
        plan.FormatVersion,
        PlanHash = PlanFingerprint.Compute(plan),   // pass to apply --expect-plan / MCP apply
        plan.Atomicity,                             // the apply guarantee (ADR-0004 addendum); not part of the hash
        plan.HasChanges,
        plan.HasDestructiveChanges,
        Changes = plan.Actions.Select(a => new
        {
            a.ObjectName,
            a.ObjectType,
            Actions = new[] { a.Operation },
            a.Risk,
            a.Sql,
            a.StatementCount,
            a.Explanation,
        }).ToList(),
        plan.Messages,
        // Objects the engine's script has statements for that this plan does not run.
        // Automation reading `changes` and `hasDestructiveChanges` has no other way to
        // learn they are in the text: both describe what executes, and the difference
        // between the two is exactly what a reviewer was left to guess at.
        plan.Excluded,
        // Pending migrations the apply would run after the declarative stage — name and checksum,
        // the file itself being what a reviewer reads. Bound by planHash.
        plan.Migrations,
        // Pending pre-stage scripts the apply runs before the declarative stage — same shape, same binding.
        Pre = plan.PreScripts,
        // The statements that run after the transactional stages have committed, each on its own (the
        // online stage, ADR-0009) — empty unless the plan was computed with the stage requested. They
        // also appear last in their object's `sql`; this list is what marks them as non-atomic. Bound by planHash.
        plan.Online,
        // The rows that break the rules this plan adds — null unless asked for. Not part of the hash: rows change.
        plan.RowChecks,
    };

    public static string ToJson(Plan plan) => JsonSerializer.Serialize(ToJsonModel(plan), JsonOptions);

    public static string ToText(Plan plan)
    {
        var sb = new StringBuilder();
        if (!plan.HasChanges)
        {
            // With gated-out messages present, "matches" would be a false claim.
            sb.AppendLine(plan.Messages.Count == 0
                ? "No changes. Database matches the desired state."
                : "No applicable changes (see messages below).");
        }
        else
        {
            sb.AppendLine($"Plan: {plan.Actions.Count} change(s)");
            foreach (var action in plan.Actions)
            {
                sb.AppendLine($"  {Marker(action.Risk)} {action.Operation,-8} {action.ObjectType,-12} {action.ObjectName}");
            }
            // The gate token: apply exactly this reviewed plan or refuse.
            sb.AppendLine($"  (apply this exact plan with --expect-plan {PlanFingerprint.Compute(plan)})");
        }

        if (plan.PreScripts.Count > 0)
        {
            sb.AppendLine($"Pending pre-stage scripts: {plan.PreScripts.Count} (run first; the plan above is as of after them; bound by the plan hash)");
            foreach (var pre in plan.PreScripts)
            {
                sb.AppendLine($"  < {pre.FileName}  sha256:{pre.Checksum}");
            }
        }

        if (plan.Migrations.Count > 0)
        {
            sb.AppendLine($"Pending migrations: {plan.Migrations.Count} (bound by the plan hash)");
            foreach (var migration in plan.Migrations)
            {
                sb.AppendLine($"  > {migration.FileName}  sha256:{migration.Checksum}");
            }
        }

        if (plan.Online.Count > 0)
        {
            sb.AppendLine($"Online stage: {plan.Online.Count} statement(s) run after the transactional stages commit, each on its own — " +
                          "they are not part of the atomic apply (bound by the plan hash)");
            foreach (var step in plan.Online)
            {
                sb.AppendLine($"  ^ {step.ObjectName}  {step.Sql}");
            }
        }

        if (plan.RowChecks is { } rowChecks)
        {
            foreach (var line in RowCheckLines(rowChecks)) sb.AppendLine(line);
        }

        if (!plan.HasChanges && (plan.Migrations.Count > 0 || plan.PreScripts.Count > 0))
        {
            sb.AppendLine($"  (apply this exact plan with --expect-plan {PlanFingerprint.Compute(plan)})");
        }

        foreach (var message in plan.Messages)
        {
            sb.AppendLine($"  [{message.Severity}] {message.Code}: {message.Text}");
        }

        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    /// <summary>The row checks as text, one rule a line and the query under each that found rows.</summary>
    internal static IEnumerable<string> RowCheckLines(IReadOnlyList<RowCheck> checks)
    {
        if (checks.Count == 0)
        {
            yield return "Row checks: the plan adds no CHECK or FOREIGN KEY to a table that already exists";
            yield break;
        }
        var broken = checks.Count(c => c.Violations > 0);
        var unknown = checks.Count(c => c.Violations is null);
        yield return $"Row checks: {checks.Count} rule(s) on tables that already exist, {broken} broken by rows there now" +
                     (unknown > 0 ? $", {unknown} not counted" : "");
        foreach (var c in checks)
        {
            var rule = $"{c.ObjectName}  {c.Constraint ?? "(unnamed)"}";
            yield return c.Violations switch
            {
                null => $"  ? {rule}  not counted: {c.Reason}",
                0 => $"  + {rule}  0 rows",
                var n => $"  ! {rule}  {n} row(s) break it",
            };
            if (c.Violations > 0) yield return $"      {c.Sql!.ReplaceLineEndings(" ")}";
        }
    }

    private static string Marker(RiskLevel risk) => risk switch
    {
        RiskLevel.Safe => "+",
        RiskLevel.Warning => "~",
        RiskLevel.Destructive => "!",
        _ => "?",
    };
}
