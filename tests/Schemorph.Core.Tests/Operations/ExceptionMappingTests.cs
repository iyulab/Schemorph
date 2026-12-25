using Schemorph.Core.Errors;
using Schemorph.Core.Migrations;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;
using Schemorph.Core.Redefine;

namespace Schemorph.Core.Tests.Operations;

/// <summary>
/// The code an exception is reported under, which the CLI and the MCP tools both read from here: an exception that says
/// what went wrong has its own code whichever operation raised it, so no surface can answer it as a failure to retry.
/// </summary>
public sealed class ExceptionMappingTests
{
    private static readonly (Exception Exception, string Code, string? Hint)[] Cases =
    [
        (new TemporaryWorkspaceException("/nowhere", new IOException("refused")), "temp_workspace_unavailable", "is writable"),
        (new MigrationException("V1 was edited"), "migration_failed", "are immutable"),
        (new MigrationException("V1 was edited", "Restore V1."), "migration_failed", "Restore V1."),
        (new RedefineException("a, b"), "redefine_failed", "Break the cycle"),
        (new UnsupportedByProviderException("x", "views", "tables"), "not_implemented", "currently supports: tables"),
        (new UnsupportedByProviderException("x", "views"), "not_implemented", null),
        (new ReviewScriptRenderer.ScriptUnavailableException("no script"), "review_script_unavailable", null),
    ];

    [Fact]
    public void An_exception_that_says_what_went_wrong_keeps_its_code_whatever_the_operation()
    {
        // A provider that claims every exception as the engine's own must not take these over.
        var provider = new FakeProvider { EngineErrorDescriber = _ => new EngineError("E1", "engine", "Engine hint.") };
        foreach (var operation in new[] { "compare_failed", "apply_failed", "inspect_failed" })
        {
            foreach (var (exception, code, hint) in Cases)
            {
                var error = SchemorphError.ForException(operation, exception, provider);

                Assert.Equal((code, SchemorphError.KindOf(code), exception.Message), (error.Code, error.Kind, error.Message));
                Assert.Null(error.Engine);
                if (hint is null) Assert.Null(error.Hint); else Assert.Contains(hint, error.Hint);
            }
        }
    }

    // ApplyOperation turns these into an Outcome that says which stage stopped, so no surface ever catches one.
    private static readonly string[] BecomeAnApplyOutcome =
        [nameof(PlanMismatchException), nameof(MigrationExecutionException), nameof(RedefineExecutionException),
         nameof(ApplyInProgressException), "HistoryUnavailableException"];

    [Fact]
    public void Every_other_exception_the_core_declares_has_a_code_of_its_own()
    {
        var declared = typeof(SchemorphError).Assembly.GetTypes().Where(t => t.IsAssignableTo(typeof(Exception)));

        Assert.Equal(declared.Select(t => t.Name).Except(BecomeAnApplyOutcome).Order(), Cases.Select(c => c.Exception.GetType().Name).Distinct().Order());
    }
}
