using Schemorph.Core.Errors;
using Schemorph.Core.Operations;

namespace Schemorph.Core.Tests.Operations;

/// <summary>
/// docs/errors.md, "A failed apply": the code and the `stage` label each failure stage is reported under. Both
/// surfaces (CLI and MCP) read this one mapping, so it is fixed here for every stage rather than only for the stages a
/// live-database test happens to provoke.
/// </summary>
public sealed class ApplyFailureMappingTests
{
    [Theory]
    [InlineData(ApplyOperation.FailureStage.DesiredState, "invalid_desired_state", null)]
    [InlineData(ApplyOperation.FailureStage.InProgress, "apply_in_progress", null)]
    [InlineData(ApplyOperation.FailureStage.PlanMismatch, "plan_mismatch", null)]
    [InlineData(ApplyOperation.FailureStage.PreStage, "pre_stage_execution_failed", "pre")]
    [InlineData(ApplyOperation.FailureStage.Publish, "apply_failed", null)]
    [InlineData(ApplyOperation.FailureStage.Redefine, "redefine_execution_failed", "redefine")]
    [InlineData(ApplyOperation.FailureStage.Migration, "migration_execution_failed", "migration")]
    [InlineData(ApplyOperation.FailureStage.Commit, "commit_failed", "commit")]
    [InlineData(ApplyOperation.FailureStage.Online, "online_execution_failed", "online")]
    public void Each_failure_stage_has_its_documented_code_and_stage_label(
        ApplyOperation.FailureStage stage, string code, string? label)
    {
        Assert.Equal((code, label), ApplyOperation.ErrorFor(stage));
    }

    [Theory]
    [InlineData(DiffOperation.FailureStage.DesiredState, "invalid_desired_state", "invalid_state")]
    [InlineData(DiffOperation.FailureStage.Compare, "compare_failed", "execution")]
    public void A_failed_diff_or_status_says_whether_the_files_or_the_comparison_failed(
        DiffOperation.FailureStage stage, string code, string kind)
    {
        Assert.Equal(code, DiffOperation.ErrorFor(stage));
        Assert.Equal(kind, SchemorphError.KindOf(code));
    }

    [Fact]
    public void Every_failure_stage_is_covered_and_reports_a_catalogued_code()
    {
        var failures = Enum.GetValues<ApplyOperation.FailureStage>().Where(s => s != ApplyOperation.FailureStage.None);

        Assert.All(failures, stage => Assert.Contains(ApplyOperation.ErrorFor(stage).Code, SchemorphError.Codes.Keys));
        Assert.Equal(9, failures.Count());   // a new stage needs its own row above
    }
}
