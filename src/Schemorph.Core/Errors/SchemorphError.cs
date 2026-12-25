using System.Collections.Frozen;
using Schemorph.Core.Migrations;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;
using Schemorph.Core.Redefine;

namespace Schemorph.Core.Errors;

/// <summary>
/// Semantic exit codes (Terraform convention). Part of the machine contract:
/// agents branch on these, so values are frozen — additions only.
/// </summary>
public enum ExitCode
{
    Success = 0,
    Error = 1,
    ChangesPending = 2,
}

/// <summary>
/// The machine-readable error contract: <c>{kind, code, message, hint}</c>.
/// <c>Kind</c> is the stable coarse category consumers branch on; <c>Code</c>
/// identifies the specific failure; <c>Message</c>/<c>Hint</c> are for humans
/// (and agents) and carry no stability guarantee. Documented in docs/errors.md —
/// keep the two in sync.
/// </summary>
public sealed record SchemorphError(string Kind, string Code, string Message, string? Hint)
{
    /// <summary>
    /// For a failed <c>apply</c>: the stage it stopped in. Absent everywhere else.
    /// Apply runs three strategies in order with no rollback between them
    /// (ADR-0004), so "where it stopped" is the difference between a database
    /// that changed and one that did not — see docs/failure-semantics.md.
    /// </summary>
    public string? Stage { get; init; }

    /// <summary>
    /// For a failed <c>apply</c>: how much of each stage had committed before the
    /// failure. Counts, not names — the ledger is the per-object record, and this
    /// exists so a caller need not read it to learn whether anything changed.
    /// </summary>
    public CommittedWork? Committed { get; init; }

    /// <summary>
    /// When the failure is an error the database engine raised: the engine's own code
    /// and whether Schemorph translated it into a next step (the message then carries
    /// the translation; an untranslated one is marked there as such). Absent when the
    /// failure was not the engine's. Present on any failure code — a comparison, an
    /// apply stage, an inspect — because the same engine error can surface on each.
    /// </summary>
    public EngineErrorInfo? Engine { get; init; }

    public static SchemorphError Create(string code, string message, string? hint = null)
        => new(KindOf(code), code, message, hint);

    /// <summary>
    /// The error an operation that threw is reported as, on every surface. An exception that says what went wrong has its
    /// own code, whichever operation raised it. Anything else is reported under <paramref name="operationCode"/>
    /// (<c>compare_failed</c>, <c>apply_failed</c>, <c>inspect_failed</c>): when <paramref name="provider"/> recognizes an
    /// engine error in it, the envelope carries the engine's code and message, the provider's translation as the hint
    /// (a cause the tool has established), and <see cref="Engine"/>; an engine error with no translation keeps no hint and
    /// is marked untranslated in the message; the rest is the exception's own message with no hint, because a guessed
    /// cause is worse than none.
    /// </summary>
    public static SchemorphError ForException(string operationCode, Exception exception, IDatabaseProvider? provider)
        => exception switch
        {
            TemporaryWorkspaceException => Create("temp_workspace_unavailable", exception.Message,
                $"Set {TemporaryWorkspaceException.EnvironmentVariables} to a directory that exists and is writable, then re-run."),
            MigrationException migration => Create("migration_failed", exception.Message,
                migration.Hint ?? "Applied migrations are immutable; add a new V####__*.sql instead of editing old ones."),
            RedefineException => Create("redefine_failed", exception.Message,
                "Break the cycle by extracting the shared logic into a separate object."),
            UnsupportedByProviderException unsupported => unsupported.ToError(),
            ReviewScriptRenderer.ScriptUnavailableException => Create("review_script_unavailable", exception.Message),
            _ => ForUnclassified(operationCode, exception, provider),
        };

    private static SchemorphError ForUnclassified(string code, Exception exception, IDatabaseProvider? provider)
    {
        var engine = provider is null ? null : EngineErrors.Find(provider, exception);
        if (engine is null) return Create(code, provider is null ? exception.Message : EngineErrors.TextOf(provider, exception));
        var message = engine.Translated ? $"{engine.Code}: {engine.Message}" : engine.Describe();
        return Create(code, message, engine.Hint) with { Engine = engine.Info };
    }

    /// <summary>
    /// Every code a surface emits, with its kind — the single source of truth for the
    /// code → kind mapping, and the list docs/errors.md ("Codes") states row for row.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Codes { get; } = new Dictionary<string, string>
    {
        // The invocation is wrong. temp_workspace_unavailable belongs here because the fix is
        // environmental (the temp variable) — retrying unchanged fails identically.
        ["invalid_arguments"] = "usage",
        ["schema_dir_not_found"] = "usage",
        ["migrations_dir_not_found"] = "usage",
        ["pre_dir_not_found"] = "usage",
        ["temp_workspace_unavailable"] = "usage",

        ["not_implemented"] = "unsupported",

        // The desired state (or its relationship to recorded history) is wrong; the fix is
        // editing files, not retrying. plan_mismatch: reality moved since the diff was
        // reviewed — re-run diff, review again, pass the new hash.
        ["invalid_desired_state"] = "invalid_state",
        ["migration_failed"] = "invalid_state",
        ["redefine_failed"] = "invalid_state",
        ["plan_mismatch"] = "invalid_state",

        // The operation itself failed against the database; retrying may help. The
        // *_execution_failed codes are stages failing against the database — a different
        // thing from the same-named invalid_state codes above, which are desired-state
        // problems found before those stages run anything. review_script_unavailable: the
        // comparison succeeded but the engine could not generate the script the review
        // document is made of, so no document is produced rather than a partial one.
        // commit_failed: every stage ran and only the session's own commit did not confirm.
        ["compare_failed"] = "execution",
        ["apply_failed"] = "execution",
        ["apply_in_progress"] = "execution",
        ["inspect_failed"] = "execution",
        ["redefine_execution_failed"] = "execution",
        ["migration_execution_failed"] = "execution",
        ["pre_stage_execution_failed"] = "execution",
        ["online_execution_failed"] = "execution",
        ["commit_failed"] = "execution",
        ["review_script_unavailable"] = "execution",
    }.ToFrozenDictionary();

    /// <summary>The kind of <paramref name="code"/>; <c>internal</c> for a code not in <see cref="Codes"/>.</summary>
    public static string KindOf(string code) => Codes.TryGetValue(code, out var kind) ? kind : "internal";
}

/// <summary>
/// What a failed apply had already committed, by strategy (ADR-0002 order).
/// <paramref name="Declarative"/> is all-or-nothing — the publish is one
/// transaction — while the others are per-script progress counts.
/// <paramref name="Pre"/> counts pre-stage scripts, which run before the declarative stage.
/// </summary>
public sealed record CommittedWork(int Declarative, int Redefines, int Migrations, int Pre = 0);
