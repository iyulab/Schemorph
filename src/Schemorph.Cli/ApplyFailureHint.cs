using Schemorph.Core.Errors;
using Schemorph.Core.Operations;

namespace Schemorph.Cli;

/// <summary>
/// The hint an apply that failed at a stage carries — what the failure left behind and how to resume. Re-running is
/// the resume path (ADR-0004): apply converges, so the fix is to correct the source and run it again — never to
/// finish the job by hand. What the hint may call "committed" depends on the outcome's durability: under Partial the
/// earlier stages stayed; under Transactional the session rolled them back (nothing committed, and saying otherwise
/// sends a reader to the database for work that is not there); and when the rollback or the commit itself did not
/// confirm, the client cannot tell — re-running either sees the work already done (an empty plan) or redoes it,
/// never doubles it. The judgment is one; the wording is each surface's own (command names, the counts a terminal
/// reader needs that the MCP envelope already carries).
/// </summary>
internal static class ApplyFailureHint
{
    /// <summary>The CLI's hint: names the commands and spells out the counts.</summary>
    public static string ForCli(ApplyOperation.Outcome outcome) =>
        outcome.Stage == ApplyOperation.FailureStage.Online
            ? OnlineCli(outcome)
            : outcome.Durability switch
            {
                ApplyOperation.Durability.RolledBack =>
                    $"The session was rolled back — nothing was committed ({DescribeRan(outcome.Attempted)} " +
                    "and undone). Fix the failing object and re-run — apply is convergent; " +
                    "see docs/failure-semantics.md.",
                ApplyOperation.Durability.Unknown =>
                    $"{DescribeAttempted(outcome.Attempted)} but the " +
                    (outcome.Stage == ApplyOperation.FailureStage.Commit ? "session's own commit" : "rollback after the failure") +
                    " did not confirm, so it is not known whether the database kept it. Run `status` (or " +
                    "`diff`) to find out, then `apply` again if needed — apply is convergent either way; " +
                    "see docs/failure-semantics.md.",
                _ =>
                    $"{Describe(outcome.Committed)} Fix the failing object and re-run — apply is convergent; " +
                    "see docs/failure-semantics.md.",
            };

    /// <summary>The MCP tool's hint: names the tools; the counts ride in the envelope's <c>committed</c>.</summary>
    public static string ForMcp(ApplyOperation.Outcome outcome) =>
        outcome.Stage == ApplyOperation.FailureStage.Online
            ? $"The transactional stages committed and stay committed; {outcome.Online?.Completed.Count ?? 0} of " +
              $"{outcome.Online?.Total ?? 0} online statement(s) completed. Fix the cause and call apply again with the " +
              "same arguments - it is convergent and finishes the rest; see docs/failure-semantics.md."
            : outcome.Durability switch
            {
                ApplyOperation.Durability.RolledBack =>
                    "The session was rolled back — nothing was committed. Re-running is the " +
                    "resume path (apply is convergent); see docs/failure-semantics.md.",
                ApplyOperation.Durability.Unknown =>
                    (outcome.Stage == ApplyOperation.FailureStage.Commit ? "The session's own commit" : "The rollback after the failure") +
                    " did not confirm, so it is not known whether the database kept the work. " +
                    "Call schemorph_status (or schemorph_diff) to find out, then apply again if " +
                    "needed — apply is convergent either way; see docs/failure-semantics.md.",
                _ => "Re-running is the resume path (apply is convergent); see docs/failure-semantics.md.",
            };

    // The online stage runs after the transactional stages have committed, one statement at a time, so the
    // hint says how far it got and that the same apply finishes it: a build that failed leaves an invalid
    // index and a constraint added NOT VALID stays unvalidated, and the next plan sees both
    // (docs/failure-semantics.md).
    private static string OnlineCli(ApplyOperation.Outcome outcome) =>
        $"{Describe(outcome.Committed)} {outcome.Online?.Completed.Count ?? 0} of {outcome.Online?.Total ?? 0} online " +
        "statement(s) completed - those stay committed. Fix the cause and re-run the same apply (with the same options) - " +
        "it is convergent and finishes the rest; see docs/failure-semantics.md.";

    private static string Describe(CommittedWork c) =>
        c is { Declarative: 0, Redefines: 0, Migrations: 0, Pre: 0 }
            ? "Nothing was committed."
            : $"Committed before the failure: {PreRan(c)}{c.Declarative} declarative change(s), " +
              $"{c.Redefines} re-definition(s), {c.Migrations} migration(s).";

    /// <summary>Pre-stage scripts lead the list when any ran — they run first — and stay out of it otherwise.</summary>
    private static string PreRan(CommittedWork c) => c.Pre == 0 ? "" : $"{c.Pre} pre-stage script(s), ";

    /// <summary>
    /// Same shape as <see cref="Describe"/>, worded for the stages where "committed"
    /// cannot be asserted as fact — the session's own commit or rollback is what failed.
    /// </summary>
    private static string DescribeAttempted(CommittedWork c) =>
        c is { Declarative: 0, Redefines: 0, Migrations: 0, Pre: 0 }
            ? "Nothing was attempted,"
            : $"Ran {PreRan(c)}{c.Declarative} declarative change(s), " +
              $"{c.Redefines} re-definition(s), {c.Migrations} migration(s),";

    private static string DescribeRan(CommittedWork c) =>
        $"{PreRan(c)}{c.Declarative} declarative change(s), {c.Redefines} re-definition(s), " +
        $"{c.Migrations} migration(s) ran";
}
