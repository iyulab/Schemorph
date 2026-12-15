using Schemorph.Cli;
using Schemorph.Core.Migrations;
using Schemorph.Core.Operations;
using Schemorph.Core.Providers;
using Schemorph.Core.Redefine;

namespace Schemorph.IntegrationTests;

/// <summary>
/// The hint a failed apply carries says what the failure left behind, and that depends on durability
/// (docs/errors.md, «A failed apply»): rolled back → nothing was committed; not confirmed → unknown, go and look;
/// partial → what committed. Reaching the rolled-back and unknown outcomes against a database needs a transactional
/// provider whose rollback or commit fails, so the judgment is pinned here on the outcome itself, for both surfaces;
/// the envelope around it is pinned by <see cref="ApplyFailureEnvelopeTests"/>. No database.
/// </summary>
public sealed class ApplyFailureHintTests
{
    /// <summary>An outcome that ran 2 declarative changes, 1 re-definition and 1 migration (and <paramref name="pre"/> pre-stage scripts).</summary>
    private static ApplyOperation.Outcome Failed(
        ApplyOperation.FailureStage stage, ApplyOperation.Durability durability, int pre = 0) =>
        new(false, stage,
            [new RawMessage("Error", "X", "boom")],
            null,
            [new RawChange("Alter", "Table", "dbo.A"), new RawChange("Alter", "Table", "dbo.B")],
            [], [],
            new RedefineRunResult(["dbo.V"], 0, []),
            new MigrationRunResult(["001"], 0, [], []),
            durability)
        {
            PreScripts = pre == 0 ? null : new MigrationRunResult(Enumerable.Range(1, pre).Select(i => $"p{i}").ToList(), 0, [], []),
        };

    [Fact]
    public void A_rolled_back_session_says_nothing_was_committed_and_what_ran_was_undone()
    {
        var outcome = Failed(ApplyOperation.FailureStage.Migration, ApplyOperation.Durability.RolledBack);

        Assert.Equal(
            "The session was rolled back — nothing was committed (2 declarative change(s), 1 re-definition(s), " +
            "1 migration(s) ran and undone). Fix the failing object and re-run — apply is convergent; " +
            "see docs/failure-semantics.md.",
            ApplyFailureHint.ForCli(outcome));
        Assert.StartsWith("The session was rolled back — nothing was committed.", ApplyFailureHint.ForMcp(outcome));
    }

    [Theory]
    [InlineData(ApplyOperation.FailureStage.Commit, "session's own commit")]
    [InlineData(ApplyOperation.FailureStage.Migration, "rollback after the failure")]
    public void An_unconfirmed_outcome_says_it_is_unknown_and_sends_the_reader_to_look(
        ApplyOperation.FailureStage stage, string whatDidNotConfirm)
    {
        var outcome = Failed(stage, ApplyOperation.Durability.Unknown);

        var cli = ApplyFailureHint.ForCli(outcome);
        Assert.StartsWith(
            $"Ran 2 declarative change(s), 1 re-definition(s), 1 migration(s), but the {whatDidNotConfirm} did not confirm, " +
            "so it is not known whether the database kept it.", cli);
        Assert.Contains("Run `status` (or `diff`) to find out", cli);

        var mcp = ApplyFailureHint.ForMcp(outcome);
        Assert.Contains(whatDidNotConfirm, mcp, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("it is not known whether the database kept the work", mcp);
        Assert.Contains("Call schemorph_status (or schemorph_diff) to find out", mcp);
    }

    [Fact]
    public void A_partial_failure_says_what_committed_with_pre_stage_scripts_first()
    {
        var outcome = Failed(ApplyOperation.FailureStage.Redefine, ApplyOperation.Durability.Committed, pre: 3);

        Assert.StartsWith(
            "Committed before the failure: 3 pre-stage script(s), 2 declarative change(s), 1 re-definition(s), " +
            "1 migration(s). Fix the failing object and re-run",
            ApplyFailureHint.ForCli(outcome));
        Assert.StartsWith("Re-running is the resume path", ApplyFailureHint.ForMcp(outcome));
    }

    [Fact]
    public void A_failure_before_anything_committed_says_so()
    {
        var outcome = new ApplyOperation.Outcome(false, ApplyOperation.FailureStage.PreStage,
            [new RawMessage("Error", "X", "boom")], null, [], [], [], null, null);

        Assert.StartsWith("Nothing was committed. Fix the failing object and re-run", ApplyFailureHint.ForCli(outcome));
    }

    [Fact]
    public void An_online_failure_says_how_far_the_stage_got_and_that_the_rest_stays_committed()
    {
        var outcome = Failed(ApplyOperation.FailureStage.Online, ApplyOperation.Durability.Committed) with
        {
            Online = new ApplyOperation.OnlineRun(
                [new OnlineStep("ix_a", "CREATE INDEX CONCURRENTLY ix_a ON a (x)")],
                new OnlineStep("ix_b", "CREATE INDEX CONCURRENTLY ix_b ON b (y)"), 3),
        };

        var cli = ApplyFailureHint.ForCli(outcome);
        Assert.StartsWith("Committed before the failure: 2 declarative change(s)", cli);
        Assert.Contains("1 of 3 online statement(s) completed - those stay committed", cli);

        var mcp = ApplyFailureHint.ForMcp(outcome);
        Assert.StartsWith("The transactional stages committed and stay committed; 1 of 3 online statement(s) completed.", mcp);
    }

    [Theory]
    [InlineData(ApplyOperation.Durability.RolledBack)]
    [InlineData(ApplyOperation.Durability.Unknown)]
    public void Only_a_known_durable_outcome_claims_committed_work(ApplyOperation.Durability durability)
    {
        var outcome = Failed(ApplyOperation.FailureStage.Migration, durability);

        Assert.DoesNotContain("Committed before the failure", ApplyFailureHint.ForCli(outcome));
    }
}
