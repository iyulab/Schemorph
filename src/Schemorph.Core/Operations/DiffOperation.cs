using Schemorph.Core.Ledger;
using Schemorph.Core.Migrations;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;
using Schemorph.Core.Redefine;

namespace Schemorph.Core.Operations;

/// <summary>
/// The diff orchestration, owned by the core so every surface (CLI verb, MCP
/// tool) renders the same operation instead of re-wiring it (architecture.md:
/// "two renderings of the same core API"). Read-only: compares, analyzes
/// programmables, judges redefines/reconciles — never writes to the database.
/// Pending pre-stage scripts are the one thing it executes, inside a simulation the
/// provider never commits, so the plan is computed as of after them.
/// </summary>
public static class DiffOperation
{
    /// <summary>Which stage produced the errors — callers map this to their error vocabulary.</summary>
    public enum FailureStage { None, Compare, DesiredState }

    /// <summary>
    /// The error code a failed <c>diff</c> or <c>status</c> is reported under — one mapping for every surface
    /// (docs/errors.md). Files that are wrong have to be edited; a comparison that could not be made, an incomplete
    /// one included, is reported as that and never as a plan.
    /// </summary>
    public static string ErrorFor(FailureStage stage)
        => stage == FailureStage.DesiredState ? "invalid_desired_state" : "compare_failed";

    /// <param name="UpdateScript">
    /// The declarative stage's update script exactly as the provider generated it —
    /// the text a publish would execute, not a reassembly of the per-change slices
    /// the plan carries for explanation. A reviewable artifact has to be the
    /// executed artifact, so this is deliberately the raw script. Null when there is
    /// nothing to publish, or when the provider produced no script for what it
    /// planned — which diagnostic explains the latter is the provider's to report.
    /// </param>
    public sealed record DiffResult(
        Plan? Plan,
        IReadOnlyList<RawMessage> Errors,
        FailureStage Stage = FailureStage.None,
        string? UpdateScript = null)
    {
        public bool Success => Plan is not null;
    }

    public static async Task<DiffResult> RunAsync(
        IDatabaseProvider provider, ILedgerStore ledger,
        string schemaDir, string connectionString, bool allowDestructive,
        CancellationToken cancellationToken = default, string? migrationsDir = null, string? preDir = null,
        bool online = false, bool checkRows = false)
    {
        // The online stage moves statements out of the apply's transaction (ADR-0009). A provider that
        // cannot plan it is refused up front — handing back a plan without the stage would let a reviewer
        // approve something that is not what they asked for.
        EnsureOnlineSupported(provider, online);

        // One load serves compare and analysis — the desired state is read and
        // classified exactly once per operation.
        var state = await provider.LoadDesiredStateAsync(schemaDir, cancellationToken);
        if (state.Errors.Count > 0)
        {
            return new DiffResult(null, state.Errors, FailureStage.DesiredState);
        }

        // Pre-stage scripts change what the comparison has to see — a rename turns drop+create into
        // nothing — so pending ones run first, in a simulation the provider never commits, and every
        // live read below goes through it. Read-only either way: nothing is recorded, and disposing the
        // simulation undoes the scripts. A provider that cannot simulate is refused rather than given
        // a plan computed as of before them, which would show exactly the drop+create they prevent.
        var prePlan = preDir is null
            ? null
            : await new MigrationRunner(provider, ledger, VersionedStage.Pre).PlanAsync(preDir, connectionString, cancellationToken);
        await using var simulation = prePlan is { Pending.Count: > 0 }
            ? await provider.BeginSimulationAsync(connectionString, cancellationToken)
            : null;
        if (prePlan is { Pending.Count: > 0 })
        {
            if (simulation is null)
            {
                // No way to plan as of after them here: the plan is the pre-stage alone, and the rest
                // is computed on the run after it (see PreStageOnly).
                // It adds no rule of its own, so there is nothing to count yet.
                return new DiffResult(
                    PreStageOnly(provider, prePlan) with { RowChecks = checkRows ? [] : null }, Array.Empty<RawMessage>());
            }
            foreach (var script in prePlan.Pending)
            {
                try
                {
                    await provider.ExecuteScriptAsync(connectionString, script.Text, simulation, cancellationToken);
                }
                catch (Exception ex)
                {
                    // The engine aborts the transaction on the first failure; nothing after it can be read.
                    // The engine's code rides on the message, so the error envelope carries it as on every other stage.
                    var engine = EngineErrors.Find(provider, ex);
                    return new DiffResult(null, new[]
                    {
                        new RawMessage("Error", "pre_stage_failed",
                            $"Pre-stage script {script.FileName} failed against the database: {EngineErrors.TextOf(provider, ex)}",
                            engine?.Info),
                    }, FailureStage.DesiredState);
                }
            }
        }

        var compared = await provider.CompareAsync(
            new CompareRequest(state, connectionString, simulation, WithholdColumnDrops: !allowDestructive, Online: online),
            cancellationToken);
        // Classification skip warnings (deploy scripts, seed DML) surface once
        // per operation, riding the compare messages into the plan.
        var messages = state.Warnings.Concat(compared.Messages).ToList();
        if (messages.Any(m => m.Severity == "Error"))
        {
            return new DiffResult(null, messages, FailureStage.Compare);
        }

        // Strategy 2: pending idempotent re-definitions join the plan (read-only —
        // checksums against the ledger; a missing ledger table reads as no history).
        var programmables = await provider.AnalyzeProgrammablesAsync(state, cancellationToken);
        if (programmables.Messages.Any(m => m.Severity == "Error"))
        {
            return new DiffResult(null, programmables.Messages, FailureStage.DesiredState);
        }
        // Dialect knowledge only a connection can supply (e.g. PostgreSQL: can
        // CREATE OR REPLACE VIEW express this file's column list against what is
        // live?) — a no-op for a provider with no such gap.
        programmables = await provider.RefineProgrammablesAsync(programmables, state, connectionString, cancellationToken, simulation);
        if (programmables.Messages.Any(m => m.Severity == "Error"))
        {
            return new DiffResult(null, programmables.Messages, FailureStage.DesiredState);
        }
        var redefinePlan = RedefineRunner.WithInvalidations(
            await new RedefineRunner(provider, ledger).PlanAsync(programmables, connectionString, cancellationToken, simulation),
            programmables, compared.TablesWithColumnChanges, compared.ProgrammablesDroppedFirst);

        // Pending migrations run in the same apply, so the plan an apply is gated on names them
        // (read-only: the ledger is consulted, nothing runs). Invalid migration inputs — a duplicate
        // version, an applied migration edited since — throw here as they do for apply.
        var migrations = migrationsDir is null
            ? Array.Empty<PlanMigration>()
            : (await new MigrationRunner(provider, ledger).PlanAsync(migrationsDir, connectionString, cancellationToken)).ForPlan;

        var plan = PlanBuilder.Build(compared with { Messages = messages }, allowDestructive,
            redefinePlan.Pending.Select(p => p.ToPlanAction()).ToList(),
            provider.Capabilities.PlanAtomicity) with
        {
            Migrations = migrations,
            PreScripts = prePlan?.ForPlan ?? Array.Empty<PlanMigration>(),
        };
        if (checkRows)
        {
            // Only the rules this plan would have checked: a table whose change is withheld gets none of its own.
            var planned = plan.Actions.Select(a => a.ObjectName).ToHashSet(StringComparer.Ordinal);
            var rules = compared.RowRules.Where(r => planned.Contains(r.ObjectName)).ToList();
            plan = plan with
            {
                RowChecks = rules.Count == 0 ? [] : await provider.CountRowsAsync(connectionString, rules, simulation, cancellationToken),
            };
        }

        return new DiffResult(
            plan,
            Array.Empty<RawMessage>(),
            UpdateScript: compared.UpdateScript);
    }

    /// <summary>
    /// Refuses the online stage (ADR-0009) on a provider that cannot plan it. Shared by diff and apply so
    /// both say the same thing, and checked before anything is read or touched.
    /// </summary>
    internal static void EnsureOnlineSupported(IDatabaseProvider provider, bool online)
    {
        if (online && !provider.Capabilities.SupportsOnlineStage)
        {
            throw new UnsupportedByProviderException(provider.Name, "the online stage",
                supported: "the online stage on providers that can run a statement outside the apply's transaction " +
                           "(PostgreSQL: concurrent index builds, constraint validation)");
        }
    }

    /// <summary>
    /// The plan when pre-stage scripts are pending and the provider cannot plan as of after them — its
    /// DDL is not transactional, or its comparison cannot read through a transaction (SQL Server: the
    /// engine compares on a connection of its own). The plan is the pre-stage alone: an apply of it runs
    /// the scripts, each committed with its ledger row, and stops; the next diff and apply see them done
    /// and plan the rest. Planning the rest now would compare against the schema before the scripts —
    /// exactly the drop+create they exist to prevent. Migrations wait for that next run too: they run
    /// after the declarative stage, which this run does not reach.
    /// </summary>
    internal static Plan PreStageOnly(IDatabaseProvider provider, MigrationPlan prePlan) =>
        new Plan(Plan.CurrentFormatVersion, Array.Empty<PlanAction>(), new[]
        {
            new PlanMessage("Warning", "SCHEMORPH014",
                $"{prePlan.Pending.Count} pre-stage script(s) pending, and this provider cannot plan as of after " +
                "them: this plan runs them only. Apply it, then diff and apply again — the rest is planned " +
                "against the schema they leave."),
        }, provider.Capabilities.PlanAtomicity)
        {
            PreScripts = prePlan.ForPlan,
        };
}
