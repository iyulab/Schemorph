namespace Schemorph.Core.Planning;

/// <summary>What kind of constraint a rule is.</summary>
public enum RowRuleKind
{
    Check,
    ForeignKey,
}

/// <summary>
/// A rule this comparison would have the engine check against rows that are already there: a CHECK or FOREIGN KEY it adds
/// to a table that exists, or one the table holds unchecked. The provider writes the query; nothing has run it.
/// </summary>
/// <param name="ObjectName">The table, as the plan's changes name it.</param>
/// <param name="Constraint">The constraint's name; null when the engine will name it.</param>
/// <param name="CountSql">A query for the number of rows that break the rule; null when the provider could not write one.</param>
/// <param name="Reason">Why there is no query; null when there is one.</param>
public sealed record RowRule(string ObjectName, string? Constraint, RowRuleKind Kind, string? CountSql, string? Reason = null);

/// <summary>
/// The rows that break one rule, counted when the plan was computed (<c>diff --check-rows</c>). It describes data that can
/// change the next moment, not what the apply executes, so <see cref="PlanFingerprint"/> does not bind it.
/// </summary>
/// <param name="Violations">How many rows break the rule; null when they could not be counted.</param>
/// <param name="Sql">The query that counted them.</param>
/// <param name="Reason">Why they could not be counted; null when they were.</param>
public sealed record RowCheck(
    string ObjectName, string? Constraint, RowRuleKind Kind, long? Violations, string? Sql, string? Reason);
