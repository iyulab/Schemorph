using Schemorph.Core.Ledger;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Core.Redefine;

/// <summary>
/// Idempotent re-definition semantics (ADR-0002 strategy 2): a programmable
/// object is (re)applied via its provider-supplied apply script when its file's
/// checksum differs from the last ledger record — or when the object has gone
/// missing from the database despite a matching checksum — in dependency order. The runner
/// owns ordering, checksum policy and ledger bookkeeping; the provider supplies
/// analysis (objects, dependencies, dialect rewrite) and script execution.
/// </summary>
public sealed class RedefineRunner(IDatabaseProvider provider, ILedgerStore ledger)
{
    public const string LedgerKind = "redefine";

    /// <summary>
    /// Splits the desired state into pending re-definitions and brownfield
    /// reconciliations, in dependency order. An object with no ledger history is
    /// not assumed pending: if its live definition already matches the file
    /// (provider judgment), it is *reconcilable* — apply records its checksum
    /// without executing anything, so adopting an existing database never
    /// redefines what already matches (ADR-0002 addendum). Read-only.
    /// </summary>
    public async Task<RedefinePlan> PlanAsync(
        ProgrammableAnalysis analysis, string connectionString, CancellationToken cancellationToken = default,
        IApplySession? session = null)
    {
        var ordered = TopologicalOrder(analysis.Objects);

        // Latest successful entry per object wins; a drop tombstone (null checksum)
        // never matches a file, so re-added objects are always pending.
        var lastChecksum = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in await ledger.ReadAsync(connectionString, LedgerKind, cancellationToken))
        {
            if (entry.Succeeded) lastChecksum[entry.ObjectName] = entry.Checksum;
        }

        var candidates = ordered
            .Where(o => !lastChecksum.TryGetValue(o.ObjectName, out var recorded)
                        || !string.Equals(recorded, ChecksumOf(o), StringComparison.OrdinalIgnoreCase))
            .ToList();

        // A matching checksum says the file is what was last applied — it says
        // nothing about whether the object is still there. The checksum is an
        // optimization over re-running an unchanged definition, valid only while
        // the object exists; existence itself is the catalog's to answer, and an
        // object the provider cannot find is re-created.
        var candidateNames = candidates.Select(o => o.ObjectName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var steady = ordered.Where(o => !candidateNames.Contains(o.ObjectName)).ToList();
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (steady.Count > 0)
        {
            var existing = await provider.FilterExistingLiveAsync(connectionString, steady, cancellationToken, session);
            var existingNames = existing.Select(o => o.ObjectName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            missing.UnionWith(steady.Where(o => !existingNames.Contains(o.ObjectName)).Select(o => o.ObjectName));
        }

        // Only history-less objects can reconcile; a recorded-but-different
        // checksum means the *files* moved on and must be re-applied. The
        // definition lookup is skipped entirely when everything has history.
        var unknown = candidates.Where(o => !lastChecksum.ContainsKey(o.ObjectName)).ToList();
        var reconcilable = unknown.Count == 0
            ? Array.Empty<ProgrammableObjectInfo>()
            : await provider.FilterMatchingLiveDefinitionsAsync(connectionString, unknown, cancellationToken, session);
        var reconcilableNames = reconcilable.Select(o => o.ObjectName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new RedefinePlan(
            ordered
                .Where(o => missing.Contains(o.ObjectName)
                            || (candidateNames.Contains(o.ObjectName) && !reconcilableNames.Contains(o.ObjectName)))
                .Select(o => new PendingRedefine(o,
                    missing.Contains(o.ObjectName) ? RedefineReason.MissingLive
                    : lastChecksum.ContainsKey(o.ObjectName) ? RedefineReason.ChecksumChanged
                    : RedefineReason.NoHistory))
                .ToList(),
            candidates.Where(o => reconcilableNames.Contains(o.ObjectName)).ToList());
    }

    /// <summary>
    /// Record reconciliations, then apply every pending re-definition — each
    /// recorded in the ledger.
    /// </summary>
    public async Task<RedefineRunResult> RunAsync(
        ProgrammableAnalysis analysis, string connectionString, IApplySession? session = null, CancellationToken cancellationToken = default)
        => await RunAsync(analysis,
            await PlanAsync(analysis, connectionString, cancellationToken), connectionString, session, cancellationToken);

    /// <summary>
    /// Execute a plan already computed by <see cref="PlanAsync"/> — the apply
    /// gate depends on this: what was shown (and fingerprinted) is exactly what
    /// runs, never a silent re-plan.
    /// </summary>
    public async Task<RedefineRunResult> RunAsync(
        ProgrammableAnalysis analysis, RedefinePlan plan, string connectionString, IApplySession? session = null, CancellationToken cancellationToken = default)
    {
        // Reconciliation is bookkeeping, not change: the checksum lands in the
        // ledger so the object has history from here on, but nothing executes.
        if (plan.Reconcilable.Count > 0)
        {
            await ledger.AppendAsync(connectionString, plan.Reconcilable
                .Select(o => new LedgerEntry(LedgerKind, o.ObjectName, "Reconcile", ChecksumOf(o),
                    Succeeded: true, Detail: o.ObjectType))
                .ToList(), session, cancellationToken);
        }

        var redefined = new List<string>();
        var settled = new List<string>();
        foreach (var obj in plan.Pending.Select(p => p.Object))
        {
            // Ledger row commits in the same transaction as the script
            // (ADR-0004) — the session's shared one when given, this call's
            // own otherwise.
            var entry = new LedgerEntry(LedgerKind, obj.ObjectName, "Redefine", ChecksumOf(obj),
                Succeeded: true, Detail: obj.ObjectType);

            // The plan was made before the declarative step ran, and that step can create an object on
            // its own: a table that calls a function in a computed column, a default or a check cannot be
            // created without the function, so the function exists by the time it is its turn. Running its
            // definition again would change nothing - and the engine refuses to alter an object something
            // is built on. When the database already holds exactly what the file says, record that and
            // leave the object alone.
            if ((await provider.FilterMatchingLiveDefinitionsAsync(connectionString, new[] { obj }, cancellationToken, session)).Count > 0)
            {
                await ledger.AppendAsync(connectionString,
                    new[] { entry with { Operation = "Reconcile" } }, session, cancellationToken);
                settled.Add(obj.ObjectName);
                continue;
            }

            try
            {
                await provider.RedefineAsync(connectionString, obj, new[] { entry }, session, cancellationToken);
            }
            catch (Exception ex)
            {
                // Never through session — see the plan doc's failure-row note.
                await ledger.AppendFailureBestEffortAsync(
                    connectionString, entry with { Succeeded = false, Detail = ex.Message }, cancellationToken);
                // What already committed is known HERE and nowhere else — a bare
                // rethrow discards it, and the caller then cannot say what the
                // database holds. Carry it out with the failure.
                throw new RedefineExecutionException(obj.ObjectName, redefined.ToList(), ex, EngineErrors.Find(provider, ex),
                    EngineErrors.TextOf(provider, ex));
            }
            redefined.Add(obj.ObjectName);
        }

        var reconciled = plan.Reconcilable.Select(o => o.ObjectName).Concat(settled).ToList();
        return new RedefineRunResult(redefined, analysis.Objects.Count - redefined.Count - reconciled.Count, reconciled);
    }

    /// <summary>
    /// Record drop tombstones for programmable objects the declarative path removed,
    /// so this strategy's history never claims a dropped object is still applied.
    /// </summary>
    public Task RecordDropsAsync(
        string connectionString, IEnumerable<RawChange> appliedChanges, IApplySession? session = null, CancellationToken cancellationToken = default)
    {
        var tombstones = appliedChanges
            .Where(c => ProgrammableObjects.IsProgrammable(c.ObjectType)
                        && PlanBuilder.Classify(c).Operation == PlanOperation.Drop)
            .Select(c => new LedgerEntry(LedgerKind, c.ObjectName, "Drop", Checksum: null,
                Succeeded: true, Detail: c.ObjectType))
            .ToList();
        return tombstones.Count == 0
            ? Task.CompletedTask
            : ledger.AppendAsync(connectionString, tombstones, session, cancellationToken);
    }

    // The checksum judges the loaded snapshot (never a re-read), so the ledger
    // records exactly the content whose apply script ran.
    private static string ChecksumOf(ProgrammableObjectInfo obj) =>
        ContentChecksum.Compute(obj.FileText);

    /// <summary>
    /// Adds the objects a declarative column change invalidates to an existing
    /// plan, in dependency order.
    ///
    /// A checksum over a file cannot see this: retype a column and every view
    /// selecting it keeps the same text while its cached metadata goes stale, so
    /// the view reports the old type until something re-defines it (what
    /// sp_refreshview papered over under SSDT). The checksum judges the object's
    /// own SQL; its effective meaning also depends on the columns upstream.
    ///
    /// Targeted by construction: only objects reading an affected table, plus the
    /// objects reading those (a view over a view is just as stale), and never
    /// anything already pending. Blanket re-definition would be simpler and would
    /// throw away the idempotent skip and brownfield reconciliation that make
    /// strategy 2 worth having.
    /// </summary>
    public static RedefinePlan WithInvalidations(
        RedefinePlan plan, ProgrammableAnalysis analysis, IReadOnlyList<string>? tablesWithColumnChanges,
        IReadOnlyList<string>? droppedFirst = null)
    {
        plan = WithDroppedFirst(plan, analysis,
            [.. droppedFirst ?? Array.Empty<string>(), .. analysis.DroppedByRedefine ?? Array.Empty<string>()]);
        if (tablesWithColumnChanges is not { Count: > 0 })
        {
            return plan;
        }

        var affected = tablesWithColumnChanges.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordered = TopologicalOrder(analysis.Objects);

        // Dependency order means an object's programmable dependencies are already
        // decided when it is reached, so one pass closes over the graph.
        var invalidated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var obj in ordered)
        {
            if ((obj.DependsOnTables ?? Array.Empty<string>()).Any(affected.Contains)
                || obj.DependsOn.Any(invalidated.Contains))
            {
                invalidated.Add(obj.ObjectName);
            }
        }

        var alreadyPlanned = plan.Pending.Select(p => p.Object.ObjectName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = ordered
            .Where(o => invalidated.Contains(o.ObjectName) && !alreadyPlanned.Contains(o.ObjectName))
            .Select(o => new PendingRedefine(o, RedefineReason.DependencyChanged))
            .ToList();
        if (additions.Count == 0)
        {
            return plan;
        }

        // Re-sorted as a whole: an addition can be an existing entry's dependency.
        var pendingByName = plan.Pending.Concat(additions)
            .ToDictionary(p => p.Object.ObjectName, StringComparer.OrdinalIgnoreCase);
        var pending = ordered
            .Where(o => pendingByName.ContainsKey(o.ObjectName))
            .Select(o => pendingByName[o.ObjectName])
            .ToList();

        // An invalidated object is re-applied, so it is no longer a candidate for
        // "matches live, just record it".
        return plan with
        {
            Pending = pending,
            Reconcilable = plan.Reconcilable.Where(o => !invalidated.Contains(o.ObjectName)).ToList(),
        };
    }

    /// <summary>
    /// The objects dropped earlier in the apply — by the declarative script ahead of its own
    /// statements (<see cref="CompareResult.ProgrammablesDroppedFirst"/>), or by another
    /// object's re-definition (<see cref="ProgrammableAnalysis.DroppedByRedefine"/>) — are
    /// gone by the time they would be reached, so each is re-created — already pending for its own reason, it keeps
    /// that reason and is marked; otherwise it is added. Never a reconciliation candidate:
    /// "matches live" stops being true the moment the declarative stage runs.
    /// </summary>
    private static RedefinePlan WithDroppedFirst(
        RedefinePlan plan, ProgrammableAnalysis analysis, IReadOnlyList<string>? droppedFirst)
    {
        if (droppedFirst is not { Count: > 0 })
        {
            return plan;
        }

        var dropped = droppedFirst.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pendingByName = plan.Pending
            .ToDictionary(p => p.Object.ObjectName, StringComparer.OrdinalIgnoreCase);
        foreach (var obj in analysis.Objects.Where(o => dropped.Contains(o.ObjectName)))
        {
            pendingByName[obj.ObjectName] = pendingByName.TryGetValue(obj.ObjectName, out var existing)
                ? existing with { DroppedFirst = true }
                : new PendingRedefine(obj, RedefineReason.MissingLive) { DroppedFirst = true };
        }

        var pending = TopologicalOrder(analysis.Objects)
            .Where(o => pendingByName.ContainsKey(o.ObjectName))
            .Select(o => pendingByName[o.ObjectName])
            .ToList();
        return plan with
        {
            Pending = pending,
            Reconcilable = plan.Reconcilable.Where(o => !dropped.Contains(o.ObjectName)).ToList(),
        };
    }

    /// <summary>Kahn topological sort, stable (alphabetical among ready nodes).</summary>
    private static List<ProgrammableObjectInfo> TopologicalOrder(IReadOnlyList<ProgrammableObjectInfo> objects)
    {
        var byName = objects.ToDictionary(o => o.ObjectName, StringComparer.OrdinalIgnoreCase);
        var remaining = objects.ToDictionary(
            o => o.ObjectName,
            o => o.DependsOn.Where(byName.ContainsKey)   // deps outside the set (e.g. tables) don't order us
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

        var order = new List<ProgrammableObjectInfo>();
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            if (ready.Count == 0)
            {
                throw new RedefineException(
                    "Dependency cycle among programmable objects: " + string.Join(", ", remaining.Keys.Order()));
            }
            foreach (var name in ready)
            {
                order.Add(byName[name]);
                remaining.Remove(name);
                foreach (var deps in remaining.Values) deps.Remove(name);
            }
        }
        return order;
    }
}

/// <summary>Why a programmable object is pending re-definition.</summary>
public enum RedefineReason
{
    /// <summary>No ledger history and the live definition does not match the file.</summary>
    NoHistory,
    /// <summary>The file's checksum differs from the last successfully applied one.</summary>
    ChecksumChanged,
    /// <summary>
    /// Its file did not change, but a column it depends on did — the object's
    /// cached metadata would otherwise describe the old shape.
    /// </summary>
    DependencyChanged,
    /// <summary>
    /// Its file is what was last applied, but the object no longer exists in
    /// the database — dropped by hand, by a CASCADE, by a partial restore — or is
    /// switched off there. The checksum cannot see this; the live catalog can.
    /// </summary>
    MissingLive,
}

/// <summary>
/// One pending re-definition and why. The strategy renders its own plan action
/// (plan explanations): the SQL is the exact idempotent script that will run,
/// the explanation states the checksum judgment behind the decision.
/// </summary>
public sealed record PendingRedefine(ProgrammableObjectInfo Object, RedefineReason Reason)
{
    /// <summary>
    /// Something earlier in the apply drops this object — the declarative script
    /// (<see cref="CompareResult.ProgrammablesDroppedFirst"/>) or another object's
    /// re-definition (<see cref="ProgrammableAnalysis.DroppedByRedefine"/>); this re-creates it.
    /// </summary>
    public bool DroppedFirst { get; init; }

    public PlanAction ToPlanAction() => new(
        Object.ObjectName, Object.ObjectType, PlanOperation.Redefine,
        Object.RiskOverride ?? (DroppedFirst ? RiskLevel.Warning : RiskLevel.Safe),
        Sql: Object.ApplyScript,
        StatementCount: Object.StatementCount,
        Explanation: (DroppedFirst ? DroppedFirstExplanation : BaseExplanation(Reason))
                     + (IsView ? " " + ViewReadExplanation : "")
                     + (Object.RiskNote is { } note ? " " + note : ""));

    private bool IsView => string.Equals(Object.ObjectType, "View", StringComparison.OrdinalIgnoreCase);

    // The read is not in sql: it changes nothing, and sql is what the apply changes.
    private const string ViewReadExplanation =
        "Before the re-definition commits, the view is read once over the rows already there; a " +
        "definition those rows break (an overflowing cast, a division by zero) fails here and keeps the previous one.";

    private const string DroppedFirstExplanation =
        "It is dropped earlier in this apply — it reads something the change removes or retypes, " +
        "or a view that has to be dropped and created again, which the database refuses while it " +
        "exists — and is re-created here from its file; see sql for the exact statement. Privileges " +
        "granted directly on it do not survive the drop and must be re-granted after apply.";

    private static string BaseExplanation(RedefineReason reason) => reason switch
    {
        RedefineReason.ChecksumChanged =>
            "The file's checksum differs from the last applied definition; re-defined idempotently — see sql for the exact statement.",
        RedefineReason.DependencyChanged =>
            "Its file is unchanged, but a column it depends on is being altered — the object's cached metadata would keep describing the old shape, so it is re-defined idempotently — see sql for the exact statement.",
        RedefineReason.MissingLive =>
            "Its file is unchanged since the last applied definition, but the object no longer exists in the database, or is switched off there (a disabled trigger); re-created idempotently and recorded — see sql for the exact statement.",
        _ =>
            "No history in the ledger and the live definition does not match the file; defined idempotently and recorded — see sql for the exact statement.",
    };
}

/// <summary>The runner's read-only judgment: what to re-apply, what to merely record.</summary>
public sealed record RedefinePlan(
    IReadOnlyList<PendingRedefine> Pending,
    IReadOnlyList<ProgrammableObjectInfo> Reconcilable);

public sealed record RedefineRunResult(
    IReadOnlyList<string> Redefined, int Skipped, IReadOnlyList<string> Reconciled);

public sealed class RedefineException(string message) : Exception(message);

/// <summary>
/// A re-definition script failed against the database. Distinct from
/// <see cref="RedefineException"/>, which is a dependency cycle in the desired
/// state (an <c>invalid_state</c> discovered before anything runs): this is an
/// execution failure, and it carries what had already committed so the caller
/// can say so instead of reporting a bare error.
/// </summary>
public sealed class RedefineExecutionException(
    string objectName, IReadOnlyList<string> redefined, Exception inner, EngineError? engine = null, string? reason = null)
    : Exception($"Re-defining {objectName} failed: {reason ?? engine?.Describe() ?? inner.Message}", inner)
{
    /// <summary>
    /// The engine error behind the failure, as the provider described it — null when
    /// the failure was not the database's (the message then carries the exception's own).
    /// </summary>
    public EngineError? Engine { get; } = engine;

    /// <summary>The object whose script failed.</summary>
    public string ObjectName { get; } = objectName;

    /// <summary>Objects re-defined (and recorded) before the failure — committed.</summary>
    public IReadOnlyList<string> Redefined { get; } = redefined;
}
