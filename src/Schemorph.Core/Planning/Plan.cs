using Schemorph.Core.Providers;

namespace Schemorph.Core.Planning;

/// <summary>What an action does to a database object.</summary>
public enum PlanOperation
{
    Create,
    Alter,
    Drop,
    /// <summary>Idempotent re-definition of a programmable object (CREATE OR ALTER).</summary>
    Redefine,
}

/// <summary>Risk classification carried by every planned action.</summary>
public enum RiskLevel
{
    Safe,
    Warning,
    Destructive,
}

/// <summary>A single planned change. The central unit of Schemorph's contract with humans and agents.</summary>
/// <param name="StatementCount">
/// How many statements <see cref="Sql"/> executes — the count `changes.Count`
/// cannot answer, since one action can fold several statements against the
/// same object (e.g. three `CREATE INDEX` on one table become a single
/// `alter`). Null exactly when <see cref="Sql"/> is: a missing count is honest
/// about an unknown attribution, the way a missing slice already is. Excluded
/// from <see cref="PlanFingerprint"/> — it describes the same executed text
/// <see cref="Sql"/> already binds, not a different execution.
/// </param>
public sealed record PlanAction(
    string ObjectName,
    string ObjectType,
    PlanOperation Operation,
    RiskLevel Risk,
    string? Sql = null,
    string? Explanation = null,
    int? StatementCount = null);

/// <summary>Diagnostic attached to a plan (e.g. engine warnings, gated-out actions).</summary>
/// <param name="ObjectName">
/// The object the message is about, when it is about one — most plan-level
/// warnings are raised while iterating a specific <see cref="PlanAction"/> and
/// already say so in <paramref name="Text"/>'s prose (design principle §3: a
/// consumer had no structured way to ask "which change caused this warning"
/// short of parsing English). Null for messages that are not about one object
/// (engine-level diagnostics, desired-state file problems raised before a plan
/// exists) — a missing name is honest here the same way a missing
/// <see cref="PlanAction.Sql"/> is: absence says "not applicable", not "not known".
/// </param>
public sealed record PlanMessage(string Severity, string Code, string Text, string? ObjectName = null);

/// <summary>
/// An object the engine's update script has statements for that this plan will not
/// execute. Distinct from an apply's excluded changes: those are changes the plan
/// held and the run left out, whereas these never became actions at all — the plan
/// dropped them while the engine's text kept them.
/// </summary>
/// <param name="Reason">
/// Why it is not executed, in the reviewer's terms rather than an error code. The
/// reader is deciding whether to sign a document containing a statement they can
/// see, so the useful answer is what the tool does with it — not which branch
/// dropped it.
/// </param>
/// <param name="Statements">
/// The withheld statements themselves, when only part of the object's change is
/// withheld (a gated column drop whose table's other changes still run). The object
/// then appears both among the plan's actions and here, so its name alone no longer
/// tells a reader which of its statements are the ones that do not run. Null when the
/// whole object is excluded — every statement for it is then withheld.
/// </param>
public sealed record PlanExclusion(string ObjectName, string Reason, string? Statements = null);

/// <summary>
/// The plan: every mutating operation is expressible as one of these before execution.
/// <c>diff</c> produces a plan and stops; <c>apply</c> produces a plan and executes it.
/// </summary>
/// <param name="Atomicity">
/// What an apply of this plan guarantees on partial failure (ADR-0004
/// addendum): the provider's declared mode, carried in the document so the
/// resume story is read from the plan instead of assumed from the tool.
/// Defaults to the weakest claim — a plan may under-claim, never over-claim.
/// Excluded from <see cref="PlanFingerprint"/>: it is a static property of the
/// provider, not part of which changes execute.
/// </param>
/// <param name="UpdateScript">
/// The declarative publish's executed text — exactly the SQL the reviewer reads
/// in the review script and the apply runs (the provider's whole update script).
/// Carried on the plan so <see cref="PlanFingerprint"/> can bind *what executes*,
/// not just the per-object action tuples: two plans that touch the same objects
/// with the same operations but different DDL are different plans, and the gate
/// must tell them apart. Null when there is nothing declarative to publish
/// (a programmable-only plan carries its scripts on the redefine actions
/// instead). NOT part of the serialized JSON model — the full text reaches
/// reviewers through the review script / <c>diff --format sql</c>; here it is a
/// fingerprint input only.
/// </param>
/// <param name="Excluded">
/// Objects the engine's update script contains statements for and this plan does
/// not execute. The script is the engine's own text, rendered verbatim so the
/// reviewed and executed artifacts stay one thing — which means it can carry DDL
/// for objects the plan drops, and a reader has no way to tell from the text
/// alone. Naming them is what keeps "reviewed" and "executed" honest about their
/// difference instead of leaving the reader to infer it from a DROP.
/// Excluded from <see cref="PlanFingerprint"/>: it is derived from the actions
/// and the script the fingerprint already binds, so it adds nothing to identity —
/// and a plan's hash must not move because it started explaining itself better.
/// </param>
public sealed record Plan(
    string FormatVersion,
    IReadOnlyList<PlanAction> Actions,
    IReadOnlyList<PlanMessage> Messages,
    ApplyAtomicity Atomicity = ApplyAtomicity.Partial,
    string? UpdateScript = null,
    IReadOnlyList<PlanExclusion>? Excluded = null,
    IReadOnlyList<PlanMigration>? Migrations = null,
    IReadOnlyList<PlanMigration>? PreScripts = null,
    IReadOnlyList<OnlineStep>? Online = null)
{
    /// <summary>
    /// Never null; empty unless the plan was computed with the online stage requested (ADR-0009). The
    /// statements that run <em>after</em> the transactional stages have committed, each on its own, in the
    /// order they run — a concurrent index build, the validation of a constraint stage 1 added
    /// <c>NOT VALID</c>. They are also part of their object's <see cref="PlanAction.Sql"/>, last; this list
    /// is what says which of those statements are not part of the atomic apply. Bound by
    /// <see cref="PlanFingerprint"/>: they execute in the apply, so a different set is a different plan.
    /// </summary>
    public IReadOnlyList<OnlineStep> Online { get; init; } = Online ?? Array.Empty<OnlineStep>();

    /// <summary>
    /// The rows that break the rules this plan adds; null when nobody asked for them to be counted, empty when they did
    /// and the plan adds no such rule to a table that exists. Not bound by <see cref="PlanFingerprint"/>.
    /// </summary>
    public IReadOnlyList<RowCheck>? RowChecks { get; init; }

    /// <summary>Never null; an empty list means the script and the plan agree.</summary>
    public IReadOnlyList<PlanExclusion> Excluded { get; init; } = Excluded ?? Array.Empty<PlanExclusion>();

    /// <summary>
    /// Never null; empty when no migrations directory was given or none is pending. Bound by
    /// <see cref="PlanFingerprint"/>: a migration the apply would run is part of what it executes.
    /// </summary>
    public IReadOnlyList<PlanMigration> Migrations { get; init; } = Migrations ?? Array.Empty<PlanMigration>();

    /// <summary>
    /// Never null; empty when no pre-stage directory was given or none is pending. The pre-stage
    /// scripts the apply runs <em>before</em> the declarative stage — the actions above are computed
    /// as of after them. Bound by <see cref="PlanFingerprint"/> like <see cref="Migrations"/>.
    /// </summary>
    public IReadOnlyList<PlanMigration> PreScripts { get; init; } = PreScripts ?? Array.Empty<PlanMigration>();

    /// <summary>
    /// Version of the machine-readable plan format (docs/plan-format.md), following
    /// Terraform's convention: the minor version increments for backward-compatible
    /// additions (consumers must ignore unknown properties); the major version
    /// increments for breaking changes. Independent of the product version.
    /// </summary>
    public const string CurrentFormatVersion = "1.13";   // 1.13: rowChecks (1.12: online[]; see docs/plan-format.md)

    public bool HasChanges => Actions.Count > 0;

    /// <summary>
    /// Whether an apply of this plan would execute anything: a change, or a pending migration or
    /// pre-stage script. <see cref="HasChanges"/> counts the declarative and re-definition actions only,
    /// which is what the plan format's <c>hasChanges</c> reports — this is what "work is pending" means.
    /// </summary>
    public bool HasPendingWork => HasChanges || Migrations.Count > 0 || PreScripts.Count > 0;

    public bool HasDestructiveChanges => Actions.Any(a => a.Risk == RiskLevel.Destructive);
}

/// <summary>
/// A pending run-once script the apply would run — a versioned migration after the declarative stage,
/// or a pre-stage script before it (<see cref="Plan.PreScripts"/>): its file name and
/// the SHA-256 of its text — the same checksum the history ledger records once it has run. The text
/// itself is not carried: a migration is reviewed as a file in the repository, and the checksum is
/// what binds the apply to the file that was reviewed.
/// </summary>
public sealed record PlanMigration(string FileName, string Checksum);
