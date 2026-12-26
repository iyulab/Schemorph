using Npgsql;
using Schemorph.Core.Ledger;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;
using Schemorph.Provider.Postgres.Shadow;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// The PostgreSQL provider (ADR-0007: native pg_catalog comparison). Built in
/// slices, and honest at every one of them: it declares the capabilities it has
/// and refuses the rest, so a partial provider never produces a result it cannot
/// stand behind. <see cref="DeclaredCapabilities"/> grows by one line per slice.
/// </summary>
public sealed class PostgresProvider : IDatabaseProvider
{
    public const string ProviderName = "postgres";

    /// <summary>
    /// What this provider can do today: the table core — reading, and
    /// diff/apply over tables, columns, constraints, indexes and the target
    /// schema itself. Every capability absent from this list must throw from
    /// <see cref="Refuse"/> — ProviderBoundaryTests pins the symmetry, and the
    /// refusal hint quotes exactly these lines.
    /// </summary>
    internal static readonly string[] DeclaredCapabilities =
        {
            "inspect", "tables", "columns", "constraints", "indexes", "schemas",
            "views", "functions", "triggers", "procedures", "migrations",
        };

    /// <summary>The refusal for a capability this provider does not declare, its hint quoting what it does.</summary>
    internal static UnsupportedByProviderException Unsupported(string capability)
        => new(ProviderName, capability, string.Join(", ", DeclaredCapabilities));

    public string Name => ProviderName;

    /// <summary>
    /// `atomicity` describes the whole apply (ADR-0004 addendum). This
    /// provider earns `transactional`: every execution call
    /// `ApplyOperation.RunAsync` (Core) makes during one apply — the
    /// declarative publish, every redefine, every migration, and their
    /// ledger rows — is threaded through a single `IApplySession`
    /// (`BeginApplySessionAsync`) this provider opens and holds until the
    /// apply either finishes (one commit) or a stage fails (one rollback).
    /// The tool owns the connection across every stage, not merely
    /// observing that one stage rolled back on its own — the bar
    /// ADR-0004's addendum sets for this declaration.
    /// </summary>
    public ProviderCapabilities Capabilities { get; } = new(
        DeclaredCapabilities, ApplyAtomicity.Transactional)
    {
        SupportsOnlineStage = true,
    };

    public async Task<InspectResult> InspectAsync(InspectRequest request, CancellationToken cancellationToken = default)
    {
        var schema = TargetSchemaOf(request.ConnectionString);
        var tables = await CatalogReader.ReadTablesAsync(
            request.ConnectionString, schema, cancellationToken: cancellationToken);
        var programmables = DesiredStateRenderer.RenderProgrammables(
            await LiveDefinitionReader.ReadAsync(request.ConnectionString, schema, cancellationToken));
        return new InspectResult([.. DesiredStateRenderer.Render(tables), .. programmables]);
    }

    /// <summary>
    /// The schema to read. InspectRequest carries only a connection string (a core
    /// record this slice does not change), so the target comes from the connection's
    /// own search path — the same place a psql session would take it from. Reading
    /// several schemas in one pass would need a new field on the core request, which
    /// belongs to a later slice.
    ///
    /// Resolution follows the engine's own rules for a search_path entry:
    /// <c>$user</c> — quoted or not, because the server default is literally
    /// <c>"$user", public</c> — means the connection's user name; unquoted names
    /// fold to lower case; quoted names are taken verbatim (with <c>""</c>
    /// unescaped); empty entries are skipped. Purely lexical on purpose: whether
    /// the schema actually exists is the reader's business, not this function's.
    /// </summary>
    internal static string TargetSchemaOf(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.SearchPath)) return "public";

        foreach (var raw in builder.SearchPath.Split(','))
        {
            var entry = raw.Trim();
            if (entry.Length == 0) continue;

            var quoted = entry.Length >= 2 && entry.StartsWith('"') && entry.EndsWith('"');
            var name = quoted
                ? entry[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
                : entry.ToLowerInvariant();
            if (name.Length == 0) continue;

            if (name == "$user")
            {
                if (!string.IsNullOrWhiteSpace(builder.Username)) return builder.Username;
                continue;   // nothing to resolve it to — the engine would skip a missing schema too
            }

            return name;
        }

        return "public";
    }

    public Task<IDesiredState> LoadDesiredStateAsync(string desiredStateDirectory, CancellationToken cancellationToken = default)
        => Task.Run<IDesiredState>(() => PostgresDesiredState.Load(desiredStateDirectory), cancellationToken);

    public async Task<CompareResult> CompareAsync(CompareRequest request, CancellationToken cancellationToken = default)
    {
        var compared = await CompareCoreAsync(
            request.DesiredState, request.ConnectionString, request.Session, cancellationToken, request.Online);
        return new CompareResult(compared.Changes, compared.Messages,
            compared.UpdateScript, compared.ChangeScripts, compared.TablesWithColumnChanges,
            compared.ViewsDroppedFirst, OnlineSteps: compared.OnlineSteps)
        {
            RowRules = RowRules.Of(TargetSchemaOf(request.ConnectionString), compared.Snapshots.Desired, compared.Snapshots.Live),
        };
    }

    public Task<IReadOnlyList<RowCheck>> CountRowsAsync(
        string connectionString, IReadOnlyList<RowRule> rules, IApplySession? session = null, CancellationToken cancellationToken = default)
        => RowRules.CountAsync(connectionString, TargetSchemaOf(connectionString), rules, session, cancellationToken);

    /// <summary>
    /// The schema is created here — on its OWN connection, committed, before the
    /// session's connection ever opens. The session's own transaction runs
    /// <c>CREATE SCHEMA IF NOT EXISTS</c> again later (<see cref="ComposeScript"/>
    /// always prepends it), and so does <c>ledger.EnsureInitializedAsync</c> on its
    /// own separate connection afterward (deliberately kept outside the session —
    /// see <c>ApplyOperation.RunAsync</c>'s note on why) — both become safe no-ops
    /// once the schema is already durably committed here.
    ///
    /// Skipping this bootstrap step lets those two "IF NOT EXISTS" statements
    /// race as UNCOMMITTED inserts into <c>pg_namespace</c> on the very first
    /// apply into a schema that does not exist yet: the session's own transaction
    /// inserts it but stays open; <c>EnsureInitializedAsync</c>'s separate
    /// connection then tries the same insert and blocks on the unique index,
    /// waiting for the first transaction to end — which it never does, because
    /// the caller (<c>ApplyOperation.RunAsync</c>) is single-threaded and is
    /// itself waiting on this call to return before it can ever commit or roll
    /// back the session. Not a Postgres-detectable deadlock — the first
    /// connection is idle-in-transaction, not blocked on anything — so it only
    /// resolves via a command timeout, surfacing as an opaque stream-read error
    /// with nothing applied.
    /// </summary>
    public async Task<IApplySession?> BeginApplySessionAsync(string connectionString, ApplySessionOptions? options = null, CancellationToken cancellationToken = default)
    {
        var schema = TargetSchemaOf(connectionString);
        await using (var bootstrap = new NpgsqlConnection(connectionString))
        {
            await bootstrap.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                $"CREATE SCHEMA IF NOT EXISTS {DesiredStateRenderer.Quote(schema)}", bootstrap);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        return await PostgresApplySession.OpenAsync(connectionString, options, cancellationToken);
    }

    public Task<IAsyncDisposable> AcquireApplyLockAsync(
        string connectionString, TimeSpan? timeout = null, Action? onWaiting = null, CancellationToken cancellationToken = default)
        => PostgresApplyLock.AcquireAsync(connectionString, timeout, onWaiting, cancellationToken);

    /// <summary>
    /// A transaction that is never committed — the session a <c>diff</c> runs pending pre-stage
    /// scripts in, so its comparison sees them done, and then discards. Unlike
    /// <see cref="BeginApplySessionAsync"/> it bootstraps nothing: a diff writes nothing durable.
    /// PostgreSQL DDL is transactional, which is what makes the simulation exact.
    /// </summary>
    public async Task<IApplySession?> BeginSimulationAsync(string connectionString, CancellationToken cancellationToken = default)
        => await PostgresApplySession.OpenAsync(connectionString, options: null, cancellationToken);

    public async Task<ApplyResult> ApplyAsync(
        ApplyRequest request,
        Func<RawChange, ChangeScript?, ChangeInclusion> includeChange,
        Action<CompareResult>? onChangesComputed = null,
        IApplySession? session = null,
        CancellationToken cancellationToken = default)
    {
        // Same-snapshot invariant: the comparison announced through the hook is
        // the one this apply executes — no second comparison, no diff-apply race.
        // Read through the session: it may already hold work this comparison has to see (a pre-stage
        // script), and when it holds none the result is the committed state, as before.
        var compared =
            await CompareCoreAsync(request.DesiredState, request.ConnectionString, session, cancellationToken, request.Online);

        // A comparison this provider cannot carry out never becomes an announced
        // plan: the hook is what the fingerprint gate and the caller's rendering
        // are built from, so failing here keeps both from existing at all.
        if (compared.Messages.Any(m => m.Severity == "Error"))
        {
            return new ApplyResult(false, Array.Empty<RawChange>(), Array.Empty<RawChange>(), compared.Messages);
        }

        // The same script AND the same attribution diff advertised: the fingerprint
        // binds both (since plan format 1.5), so anything the gate hashes has to be
        // produced identically on this path — the asymmetry that broke the gate once.
        onChangesComputed?.Invoke(new CompareResult(
            compared.Changes, Array.Empty<RawMessage>(),
            compared.UpdateScript, compared.ChangeScripts, compared.TablesWithColumnChanges,
            compared.ViewsDroppedFirst, OnlineSteps: compared.OnlineSteps));

        // The gate reads the same attribution the hook just announced — the plan
        // built there and the filter applied here must classify identically, or
        // the apply executes something the plan gated out.
        var attributed = compared.ChangeScripts
            .ToDictionary(s => s.ObjectName, StringComparer.Ordinal);
        var verdicts = compared.Changes.ToDictionary(
            c => c, c => includeChange(c, attributed.GetValueOrDefault(c.ObjectName)));

        var included = compared.Changes.Where(c => verdicts[c] != ChangeInclusion.Exclude).ToList();
        var excluded = compared.Changes.Where(c => verdicts[c] == ChangeInclusion.Exclude).ToList();
        var withoutDestructive = compared.Changes
            .Where(c => verdicts[c] == ChangeInclusion.IncludeWithoutDestructive).ToList();

        // Exclusions are masked BEFORE synthesis: an excluded drop keeps its
        // table out of the script entirely, rather than being filtered out of
        // statements after the fact. A change kept without its destructive part is
        // masked the same way, one level down: the columns it would drop stay on the
        // desired side, so synthesis never writes their DROP.
        var (desired, live) = MaskExclusions(
            compared.Snapshots.Desired, compared.Snapshots.Live, excluded, withoutDestructive);
        var includedNames = included.Select(c => c.ObjectName).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<DdlSynthesizer.Statement> statements = WithPrerequisites(
            DropStatements(compared.Undeclared.Where(u => includedNames.Contains(u.ObjectName)),
                compared.ViewsDroppedFirst, compared.ViewReads, TargetSchemaOf(request.ConnectionString)).ToList(),
            compared.Prerequisites,
            DdlSynthesizer.Synthesize(TargetSchemaOf(request.ConnectionString), desired, live, request.Online));

        // Masking removes work, so it can also remove the statement an included
        // change needed — the pairing has to be re-checked against what will
        // actually run, not only against the unmasked comparison above.
        if (SynthesisGap(included, statements) is { } gap)
        {
            return new ApplyResult(false, Array.Empty<RawChange>(), excluded, new[] { gap });
        }

        // The online stage's statements are not executed here: the transaction this call runs in has to
        // commit first. They are handed back, in the order they run, for the caller's post-commit step.
        var transactional = statements.Where(s => !s.Online).ToList();
        var onlineSteps = statements.Where(s => s.Online).Select(s => new OnlineStep(s.ObjectName, s.Sql)).ToList();

        if (transactional.Count > 0)
        {
            try
            {
                await PostgresScriptExecutor.ExecuteAsync(
                    request.ConnectionString,
                    ComposeScript(TargetSchemaOf(request.ConnectionString), transactional),
                    Array.Empty<LedgerEntry>(),
                    session is null ? null : PostgresApplySession.From(session),
                    cancellationToken);
            }
            catch (PostgresException ex)
            {
                // The engine's own message, plus a curated hint for the SQLSTATE codes an
                // apply actually hits in practice — an unrecognized code is marked as
                // untranslated rather than given a guessed hint.
                var engine = PostgresSqlStateHints.Describe(ex);
                // A refused drop: name what still depends on the relations this apply changes — the
                // engine puts that only in the withheld Detail (see PostgresDependents).
                if (ex.SqlState == "2BP01")
                {
                    var dependents = await PostgresDependents.FindAsync(request.ConnectionString,
                        TargetSchemaOf(request.ConnectionString),
                        statements.Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToList(),
                        cancellationToken);
                    if (dependents.Count > 0)
                        engine = engine with { Hint = PostgresDependents.AppendTo(engine.Hint, dependents) };
                }
                return new ApplyResult(false, Array.Empty<RawChange>(), excluded,
                    new[] { new RawMessage("Error", engine.Code, engine.Text) })
                {
                    Engine = engine,
                };
            }
        }

        return new ApplyResult(true, included, excluded, Array.Empty<RawMessage>()) { OnlineSteps = onlineSteps };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A connection of its own and no transaction, which is the whole point: <c>CREATE INDEX CONCURRENTLY</c>
    /// and <c>DROP INDEX CONCURRENTLY</c> refuse to run inside one. Three consequences, each learned by
    /// how the engine behaves rather than assumed:
    /// <list type="bullet">
    /// <item>Every command carries exactly one statement. Npgsql sends a command with several statements as
    /// one implicit transaction, and the concurrent forms fail in it.</item>
    /// <item><c>SET LOCAL</c> and <c>set_config(…, true)</c> end with the transaction they are in; outside
    /// one they vanish at once. The schema (the index definitions leave the table unqualified) and the lock
    /// timeout are therefore set for the session, on this connection only - the pool resets them when the
    /// connection is returned, which a test checks.</item>
    /// <item>The default 30-second command timeout would cut a build of a large table short. The connection
    /// gets none (<see cref="PostgresCommandTimeout"/>); what bounds waiting is the lock timeout, which is the user's to set.</item>
    /// </list>
    /// </remarks>
    public async Task ExecuteOnlineStepAsync(
        string connectionString, OnlineStep step, TimeSpan? lockTimeout = null, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(PostgresCommandTimeout.ForWork(connectionString));
        await connection.OpenAsync(cancellationToken);

        await using (var schema = new NpgsqlCommand(
            $"SET search_path TO {DesiredStateRenderer.Quote(TargetSchemaOf(connectionString))}", connection))
        {
            await schema.ExecuteNonQueryAsync(cancellationToken);
        }

        if (lockTimeout is { } timeout)
        {
            await using var limit = new NpgsqlCommand("SELECT set_config('lock_timeout', @value, false)", connection);
            limit.Parameters.AddWithValue("value", $"{(long)timeout.TotalMilliseconds}ms");
            await limit.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(step.Sql, connection);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException ex)
        {
            // Wrapped so the error is described for the stage it happened in: the ordinary hints speak of
            // a transaction that rolled back, which is not what happened to a statement run after the commit.
            throw new PostgresOnlineStepException(ex);
        }
    }

    public Task ExecuteScriptAsync(string connectionString, string script, IApplySession? session = null, CancellationToken cancellationToken = default)
        => ExecuteScriptAsync(connectionString, script, Array.Empty<LedgerEntry>(), session, cancellationToken);

    /// <summary>
    /// A <see cref="PostgresException"/> is the server rejecting a statement — its SQLSTATE,
    /// primary message, and the curated hint where <see cref="PostgresSqlStateHints"/> has one.
    /// Client-side failures (a refused connection, a timeout before the server answered) carry
    /// no SQLSTATE and are not described here.
    /// </summary>
    public EngineError? DescribeEngineError(Exception exception) => exception switch
    {
        PostgresOnlineStepException online => PostgresSqlStateHints.DescribeOnline(online.Engine),
        PostgresException pg => PostgresSqlStateHints.Describe(pg),
        _ => null,
    };

    /// <summary>
    /// Npgsql reports its own command timeout as <c>Exception while reading from stream</c>. A connection that is not
    /// answered, or a pool with none left, has a timeout inside it too and says what it is.
    /// </summary>
    public string? DescribeCommandTimeout(Exception exception)
        => exception is NpgsqlException { InnerException: TimeoutException } and not PostgresException
            && exception.Message.StartsWith("Exception while reading", StringComparison.Ordinal)
            ? "The statement did not finish within the connection's Command Timeout, and the client gave up on it. " +
              "Raise it in the connection string (Command Timeout=<seconds>, 0 for no limit); without one, reading the catalog " +
              "and setting up the history ledger have 30 seconds. If the statement was waiting for a lock, pg_stat_activity shows the session holding it."
            : null;

    /// <summary>
    /// Redefine scripts (P3) carry bare, unqualified object names — the same
    /// single-schema convention <see cref="PostgresTable.Name"/> uses — so unlike
    /// <see cref="ComposeScript"/>'s declarative script, which the caller
    /// already schema-qualifies, this path must set the target schema itself
    /// before running: the redefine runner (core, provider-agnostic) has no
    /// schema of its own to prepend, and the connection's own resolved
    /// search_path (what <see cref="TargetSchemaOf"/> reports) is not
    /// guaranteed to be what the session would use without saying so — the
    /// same reason the declarative path sets it explicitly rather than relying
    /// on the connection default.
    /// </summary>
    public Task ExecuteScriptAsync(
        string connectionString, string script,
        IReadOnlyList<LedgerEntry> ledgerEntries, IApplySession? session = null, CancellationToken cancellationToken = default)
        => PostgresScriptExecutor.ExecuteAsync(
            connectionString,
            $"SET LOCAL search_path TO {DesiredStateRenderer.Quote(TargetSchemaOf(connectionString))};\n{script}",
            ledgerEntries,
            session is null ? null : PostgresApplySession.From(session),
            cancellationToken);

    /// <inheritdoc/>
    /// <remarks>
    /// The read is one statement after the definition, in the same transaction — the apply's one session when given,
    /// so a failed read rolls the whole apply back (Transactional). Casting the row to text runs every column's output
    /// function, so no column is left uncomputed; <c>max</c> makes it every row. The engine's SQLSTATE comes through
    /// unchanged (<c>22003</c> for an overflowing cast, <c>22012</c> for a division by zero).
    /// </remarks>
    public Task RedefineAsync(
        string connectionString, ProgrammableObjectInfo obj,
        IReadOnlyList<LedgerEntry> ledgerEntries, IApplySession? session = null, CancellationToken cancellationToken = default)
        => PostgresScriptExecutor.ExecuteAsync(
            connectionString,
            $"SET LOCAL search_path TO {DesiredStateRenderer.Quote(TargetSchemaOf(connectionString))};\n{obj.ApplyScript}",
            ledgerEntries,
            session is null ? null : PostgresApplySession.From(session),
            cancellationToken,
            read: obj.ObjectType == "View"
                ? $"SELECT max(length(t::text)) FROM {DesiredStateRenderer.Quote(obj.ObjectName)} AS t"
                : null);

    /// <summary>
    /// P3: views, functions, procedures and triggers, analyzed by
    /// <see cref="PostgresProgrammables"/> from the files <see cref="PostgresDesiredState"/>
    /// classified as exactly one programmable statement.
    /// </summary>
    public Task<ProgrammableAnalysis> AnalyzeProgrammablesAsync(IDesiredState desiredState, CancellationToken cancellationToken = default)
        => Task.FromResult(PostgresProgrammables.Analyze(PostgresDesiredState.From(desiredState).ProgrammableFiles));

    /// <summary>
    /// Brownfield reconciliation is not attempted (unlike the SQL Server
    /// provider's <c>sys.sql_modules</c> text match): <c>pg_get_viewdef</c> and
    /// its siblings return the engine's re-rendered canonical form, not the
    /// deployed text verbatim, so a textual comparison would almost never
    /// match even when the definitions agree. Returning nothing here is safe,
    /// not merely simple — every history-less object goes through
    /// <c>CREATE OR REPLACE</c> once, which is idempotent by construction, and
    /// the ledger records it from then on. The cost is one redundant
    /// re-definition on first adoption of an already-matching live object, not
    /// a false match that would silently adopt a differing one.
    /// </summary>
    public Task<IReadOnlyList<ProgrammableObjectInfo>> FilterMatchingLiveDefinitionsAsync(
        string connectionString, IReadOnlyList<ProgrammableObjectInfo> objects, CancellationToken cancellationToken = default,
        IApplySession? session = null)
        => Task.FromResult<IReadOnlyList<ProgrammableObjectInfo>>(Array.Empty<ProgrammableObjectInfo>());

    /// <inheritdoc/>
    public Task<IReadOnlyList<ProgrammableObjectInfo>> FilterExistingLiveAsync(
        string connectionString, IReadOnlyList<ProgrammableObjectInfo> objects, CancellationToken cancellationToken = default,
        IApplySession? session = null)
        => PostgresLiveProgrammables.FilterExistingAsync(
            connectionString, TargetSchemaOf(connectionString), objects, cancellationToken, session);

    /// <inheritdoc/>
    public Task<ProgrammableAnalysis> RefineProgrammablesAsync(
        ProgrammableAnalysis analysis, IDesiredState desiredState, string connectionString,
        CancellationToken cancellationToken = default, IApplySession? session = null)
        => ViewRedefinePlanner.RefineAsync(
            analysis, PostgresDesiredState.From(desiredState).ModelTexts,
            connectionString, TargetSchemaOf(connectionString), cancellationToken, session);

    // ------------------------------------------------------------- pipeline

    private sealed record Snapshots(IReadOnlyList<PostgresTable> Desired, IReadOnlyList<PostgresTable> Live);

    /// <summary>
    /// One comparison pass and everything derived from it — including the
    /// messages that decide whether it may become a plan at all.
    /// </summary>
    private sealed record Compared(
        IReadOnlyList<RawChange> Changes,
        Snapshots Snapshots,
        string? UpdateScript,
        IReadOnlyList<ChangeScript> ChangeScripts,
        IReadOnlyList<RawMessage> Messages,
        IReadOnlyList<string> TablesWithColumnChanges,
        IReadOnlyList<PostgresLiveProgrammables.Undeclared> Undeclared,
        IReadOnlyList<string> ViewsDroppedFirst,
        IReadOnlyList<PostgresLiveProgrammables.ViewRead> ViewReads,
        IReadOnlyList<PrerequisiteFunctions.Prerequisite> Prerequisites)
    {
        /// <summary>The online stage's statements, in the order they run; empty unless it was requested.</summary>
        public IReadOnlyList<OnlineStep> OnlineSteps { get; init; } = Array.Empty<OnlineStep>();
    }

    /// <summary>
    /// The shadow pipeline (ADR-0007): desired state applied to a scratch
    /// schema, both sides read back in comparison mode, compared structurally.
    /// With <paramref name="online"/> the statements the apply's transaction cannot do well are planned
    /// as the online stage (ADR-0009) — see <see cref="DdlSynthesizer.Synthesize"/>.
    /// </summary>
    private async Task<Compared> CompareCoreAsync(
        IDesiredState desiredState, string connectionString, IApplySession? session, CancellationToken cancellationToken,
        bool online = false)
    {
        var state = PostgresDesiredState.From(desiredState);
        var schema = TargetSchemaOf(connectionString);

        var declaredObjects = PostgresProgrammables.Analyze(state.ProgrammableFiles).Objects;
        IReadOnlyList<PostgresTable> desired;
        ShadowSchema.Applied called;
        await using (var shadow = await ShadowSchema.CreateAsync(connectionString, cancellationToken))
        {
            called = await shadow.ApplyAsync(state.ModelTexts, sourceSchema: schema, cancellationToken, declaredObjects);
            desired = await CatalogReader.ReadTablesAsync(
                connectionString, shadow.Name, normalizeSameSchemaReferences: true, cancellationToken,
                resolvedAlsoIn: schema);
        }
        // The live side reads through the session when there is one; the shadow above is its own,
        // committed schema and stays on its own connection.
        var live = await CatalogReader.ReadTablesAsync(
            connectionString, schema, normalizeSameSchemaReferences: true, cancellationToken, session);
        var tableChanges = SnapshotComparer.Compare(desired, live);
        RefuseRepartitioning(desired, live);

        // Programmable objects are created and changed by re-definition, never here —
        // but a file that is deleted leaves its object behind, and only a comparison of
        // the live catalog against the files can see that. Deleting the file is how the
        // desired state says "drop it" (what the SQL Server provider's engine does for
        // every object not in source), so each one becomes a Delete, dropped first.
        var declared = declaredObjects.Select(o => o.ObjectName).ToHashSet(StringComparer.Ordinal);
        var declaredRoutines = PostgresProgrammables.DeclaredRoutinesOf(declaredObjects);
        var (undeclared, keptOverloads, sameOverload) = await PostgresLiveProgrammables.ReadUndeclaredAsync(
            connectionString, schema, declared, declaredRoutines, cancellationToken, session);

        // A declared view that reads what this change removes — a table, a column, a view
        // no file declares — or a column whose type changes blocks that statement
        // (2BP01 / 0A000) for as long as it exists, and re-definition only runs after the
        // declarative stage. So it goes first too, and the redefine stage re-creates it.
        var viewReads = await PostgresLiveProgrammables.ReadViewReadsAsync(connectionString, schema, cancellationToken, session);
        var viewCalls = await PostgresLiveProgrammables.ReadViewCallsAsync(connectionString, schema, cancellationToken, session);
        var viewsDroppedFirst = ViewsDroppedFirst(
            desired, live,
            declaredObjects.Where(o => o.ObjectType == "View").Select(o => o.ObjectName).ToHashSet(StringComparer.Ordinal),
            undeclared, viewReads, viewCalls);

        IReadOnlyList<RawChange> changes =
            [.. undeclared.Select(u => new RawChange("Delete", u.ObjectType, u.ObjectName)),
             .. tableChanges];
        var prerequisites = await PrerequisiteFunctions.ReadAsync(
            connectionString, schema, called, declaredObjects, cancellationToken, session);
        IReadOnlyList<DdlSynthesizer.Statement> statements = WithPrerequisites(
            DropStatements(undeclared, viewsDroppedFirst, viewReads, schema).ToList(),
            prerequisites,
            DdlSynthesizer.Synthesize(schema, desired, live, online));
        // The reviewed script is the transactional one - the online statements are listed beside it, not in
        // it, so the text that is "one transaction" never contains a statement that cannot be in one.
        var transactional = statements.Where(s => !s.Online).ToList();
        var updateScript = transactional.Count == 0 ? null : ComposeScript(schema, transactional);

        // Synthesis is what executes here, so an unsynthesized change is not a
        // missing explanation — it is a change that cannot happen. Reported as an
        // Error on the comparison, which fails every verb that reads it rather
        // than handing anyone a plan the provider cannot carry out.
        var messages = (SynthesisGap(changes, statements) is { } gap ? new[] { gap } : Array.Empty<RawMessage>())
            .Concat(keptOverloads.Select(KeptOverloadWarning))
            .Concat(LockWarnings(statements, online))
            .Concat(DefaultPartitionWarnings(desired, live))
            .Concat(sameOverload.Select(names => new RawMessage("Error", "SCHEMORPH004",
                $"{string.Join(" and ", names)} are one overload: the engine resolves their argument types to the " +
                "same types, so two files define it. Keep one.")))
            .ToList();

        return new Compared(changes, new Snapshots(desired, live), updateScript,
            AttributeStatements(statements, desired, live), messages,
            SnapshotComparer.TablesWithColumnChanges(desired, live), undeclared,
            viewsDroppedFirst, viewReads, prerequisites)
        {
            OnlineSteps = statements.Where(s => s.Online).Select(s => new OnlineStep(s.ObjectName, s.Sql)).ToList(),
        };
    }

    /// <summary>
    /// What the engine has no statement for: another partition key, an ordinary table that becomes partitioned or a
    /// partition, a partition that moves. Each takes a new table and the rows moved over, which is a migration's work;
    /// planning it as a drop and a create would lose them.
    /// </summary>
    private static void RefuseRepartitioning(IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live)
    {
        var (wanted, existing) = (new PartitionTree(desired), new PartitionTree(live));
        var refused = desired
            .Select(want => (want.Name, Why: existing.Find(want.Name) is { } have
                ? PartitionTree.NoWayFrom(wanted, existing, want, have) : null))
            .Where(t => t.Why is not null).ToList();
        if (refused.Count == 0) return;

        throw Unsupported(
            "changing how an existing table is partitioned; move the rows to a new table in a migration (" +
            string.Join(", ", refused.Select(t => $"{DesiredStateRenderer.Quote(t.Name)}: {t.Why}")) + ")");
    }

    /// <summary>
    /// <c>SCHEMORPH111</c>, one per partitioned table: a partition is added, or gets another bound, next to a default
    /// partition that stays.
    /// </summary>
    private static IEnumerable<RawMessage> DefaultPartitionWarnings(
        IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live)
    {
        var liveByName = live.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var defaults = desired.Where(t => t.PartitionOf is { Bound: "DEFAULT" }
                && liveByName.GetValueOrDefault(t.Name)?.PartitionOf == t.PartitionOf)
            .ToDictionary(t => t.PartitionOf!.Parent, t => t.Name, StringComparer.Ordinal);
        return desired
            .Where(t => t.PartitionOf is { } of && defaults.ContainsKey(of.Parent)
                && liveByName.GetValueOrDefault(t.Name)?.PartitionOf != of)
            .GroupBy(t => t.PartitionOf!.Parent, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new RawMessage("Warning", "SCHEMORPH111",
                $"{g.Key}: its default partition {defaults[g.Key]} is scanned for rows that belong to " +
                $"{string.Join(", ", g.Select(t => t.Name))}, and one such row fails the apply. Move them out first, in a pre-stage script."));
    }

    /// <summary>
    /// The declared views the declarative statements cannot run past: each reads a table
    /// this change drops, a column it drops or whose type or generation it changes, or a
    /// view no file declares (dropped by this change) — plus every declared view reading
    /// one of those, since dropping a view another reads is refused the same way. A view
    /// reading only columns that stay as they are is not touched.
    /// </summary>
    internal static IReadOnlyList<string> ViewsDroppedFirst(
        IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live,
        IReadOnlySet<string> declaredViews,
        IReadOnlyList<PostgresLiveProgrammables.Undeclared> undeclared,
        IReadOnlyList<PostgresLiveProgrammables.ViewRead> reads,
        IReadOnlyList<PostgresLiveProgrammables.ViewCall>? calls = null)
    {
        var desiredByName = desired.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var liveByName = live.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var (desiredTree, liveTree) = (new PartitionTree(desired), new PartitionTree(live));
        var undeclaredViews = undeclared.Where(u => u.ObjectType == "View")
            .Select(u => u.ObjectName).ToHashSet(StringComparer.Ordinal);

        bool Removed(PostgresLiveProgrammables.ViewRead read)
        {
            if (undeclaredViews.Contains(read.Source)) return true;
            if (!liveByName.TryGetValue(read.Source, out var have)) return false;
            if (!desiredByName.TryGetValue(read.Source, out var want)) return true;
            if (read.Column is null) return false;
            // A partition's columns are the ones of the table at the top.
            (want, have) = (desiredTree.Root(want), liveTree.Root(have));
            var wantColumn = want.Columns.FirstOrDefault(c => c.Name == read.Column);
            var haveColumn = have.Columns.FirstOrDefault(c => c.Name == read.Column);
            return wantColumn is null
                || haveColumn is not null
                   && (wantColumn.TypeClause != haveColumn.TypeClause || wantColumn.GeneratedAs != haveColumn.GeneratedAs
                       || wantColumn.GeneratedAs is not null && wantColumn.GeneratedKind != haveColumn.GeneratedKind);
        }

        // A declared view that calls a routine overload no file declares any more blocks that
        // overload's drop (2BP01) the same way: it goes first, and the redefine stage re-creates it
        // calling what the desired state now has. A view calling an overload that stays is not touched.
        var undeclaredOverloads = undeclared.SelectMany(u => u.Signatures).ToHashSet(StringComparer.Ordinal);
        var dropped = reads.Where(r => declaredViews.Contains(r.View) && Removed(r))
            .Select(r => r.View)
            .Concat((calls ?? []).Where(c => declaredViews.Contains(c.View) && undeclaredOverloads.Contains(c.Signature))
                .Select(c => c.View))
            .ToHashSet(StringComparer.Ordinal);
        bool grew;
        do
        {
            grew = false;
            foreach (var read in reads)
            {
                if (declaredViews.Contains(read.View) && dropped.Contains(read.Source) && dropped.Add(read.View))
                {
                    grew = true;
                }
            }
        } while (grew);

        return dropped.OrderBy(v => v, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The DROP statements that run ahead of every table statement, because a view that
    /// reads a table or a column blocks that table's drop or that column's drop or retype
    /// (SQLSTATE 2BP01 / 0A000) for as long as it exists: undeclared triggers, then the
    /// undeclared views and the declared views dropped first together — a view that reads
    /// another ahead of the one it reads — then undeclared routines (a view may call one).
    /// A declared view is dropped <c>IF EXISTS</c>: the redefine stage re-creates it, and a
    /// declared view reading an undeclared one that the same change drops is gone already
    /// if anything else removed it.
    /// </summary>
    /// <summary>
    /// The declarative statements in the order they run: the drops, then the declared functions a table
    /// statement calls that the database does not hold yet (see <see cref="PrerequisiteFunctions"/>), then the
    /// table statements. Each such function is carried by the first calling table that has a statement here —
    /// it is created on that table's way, so a table whose change is left out of the apply does not take it
    /// along, and one with no statement at all needs none.
    /// </summary>
    private static IReadOnlyList<DdlSynthesizer.Statement> WithPrerequisites(
        IReadOnlyList<DdlSynthesizer.Statement> drops,
        IReadOnlyList<PrerequisiteFunctions.Prerequisite> prerequisites,
        IReadOnlyList<DdlSynthesizer.Statement> tables)
    {
        if (prerequisites.Count == 0) return [.. drops, .. tables];

        var carried = tables.Select(t => t.ObjectName).ToHashSet(StringComparer.Ordinal);
        var creates = prerequisites
            .Select(p => (p, Table: p.CallingTables.FirstOrDefault(carried.Contains)))
            .Where(x => x.Table is not null)
            .Select(x => new DdlSynthesizer.Statement(x.Table!, x.p.Sql))
            .ToList();
        return [.. drops, .. creates, .. tables];
    }

    private static IEnumerable<DdlSynthesizer.Statement> DropStatements(
        IEnumerable<PostgresLiveProgrammables.Undeclared> undeclared,
        IReadOnlyList<string> viewsDroppedFirst,
        IReadOnlyList<PostgresLiveProgrammables.ViewRead> reads,
        string schema)
    {
        var all = undeclared.ToList();
        var views = all.Where(u => u.ObjectType == "View")
            .ToDictionary(u => u.ObjectName, u => u.DropStatements, StringComparer.Ordinal);
        foreach (var name in viewsDroppedFirst)
        {
            views[name] = [$"DROP VIEW IF EXISTS {DesiredStateRenderer.Quote(schema)}.{DesiredStateRenderer.Quote(name)};"];
        }
        var edges = reads.Where(r => views.ContainsKey(r.View) && views.ContainsKey(r.Source))
            .Select(r => (r.View, r.Source)).Distinct().ToList();

        IEnumerable<(string Name, IReadOnlyList<string> Sql)> ordered =
            [.. all.Where(u => u.ObjectType == "DmlTrigger").Select(u => (u.ObjectName, u.DropStatements)),
             .. PostgresLiveProgrammables.ReadersFirst(views.Keys, edges).Select(v => (v, views[v])),
             .. all.Where(u => u.ObjectType is not ("DmlTrigger" or "View")).Select(u => (u.ObjectName, u.DropStatements))];
        return ordered.SelectMany(o => o.Sql.Select(sql => new DdlSynthesizer.Statement(o.Name, sql)));
    }

    /// <summary>
    /// The per-change slices the plan carries to explain itself — descriptive only:
    /// what executes is always the whole update script. Attribution is exact here
    /// rather than inferred, because synthesis records the table each statement
    /// belongs to as it emits it; there is no script to parse back.
    ///
    /// <c>Rebuild</c> is always false: this provider alters in place and has no
    /// table-rebuild path, so claiming one would warn about a cost nobody pays.
    /// </summary>
    private static IReadOnlyList<ChangeScript> AttributeStatements(
        IReadOnlyList<DdlSynthesizer.Statement> statements,
        IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live)
    {
        var desiredByName = desired.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var liveByName = live.ToDictionary(t => t.Name, StringComparer.Ordinal);

        return statements
            .GroupBy(s => s.ObjectName, StringComparer.Ordinal)
            .Select(g => WithDestructiveSplit(g.ToList(), new ChangeScript(
                g.Key,
                string.Join("\n", g.Select(s => s.Sql)),
                Rebuild: false,
                AddsNotNullWithoutDefault: AddsNotNullWithoutDefault(
                    desiredByName.GetValueOrDefault(g.Key),
                    liveByName.GetValueOrDefault(g.Key)),
                RecreatesColumn: RecreatesColumn(
                    desiredByName.GetValueOrDefault(g.Key),
                    liveByName.GetValueOrDefault(g.Key)),
                DropsColumn: DropsColumn(
                    desiredByName.GetValueOrDefault(g.Key),
                    liveByName.GetValueOrDefault(g.Key)),
                DropsIndex: DropsIndex(
                    desiredByName.GetValueOrDefault(g.Key),
                    liveByName.GetValueOrDefault(g.Key)),
                StatementCount: g.Count(),
                AddsColumn: AddsColumn(
                    desiredByName.GetValueOrDefault(g.Key),
                    liveByName.GetValueOrDefault(g.Key)))))
            .ToList();
    }

    /// <summary>
    /// Whether this table gains a column the live one does not have. Only for a table on
    /// both sides — a created table's columns are not additions to anything.
    /// </summary>
    private static bool AddsColumn(PostgresTable? want, PostgresTable? have)
    {
        if (want is null || have is null || want.PartitionOf is not null) return false;   // a partition's columns are its parent's

        var existing = have.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);

        return want.Columns.Any(c => !existing.Contains(c.Name));
    }

    /// <summary>
    /// Separates the statements that lose data from the rest of one table's change —
    /// exact, because synthesis marked them as it wrote them
    /// (<see cref="DdlSynthesizer.Statement.LosesData"/>). The remainder is the same
    /// statements in the same order that synthesis produces when those columns are kept
    /// (<see cref="MaskExclusions"/>), which is what makes the plan's text and the apply's
    /// text one thing. Nothing is split when nothing would remain: the change is then
    /// gated whole, and a split would promise an action with no statement.
    /// </summary>
    private static ChangeScript WithDestructiveSplit(
        IReadOnlyList<DdlSynthesizer.Statement> statements, ChangeScript script)
    {
        var losing = statements.Where(s => s.LosesData).ToList();
        var remainder = statements.Where(s => !s.LosesData).ToList();
        if (losing.Count == 0 || remainder.Count == 0) return script;

        return script with
        {
            DestructiveSql = string.Join("\n", losing.Select(s => s.Sql)),
            RemainderSql = string.Join("\n", remainder.Select(s => s.Sql)),
            RemainderStatementCount = remainder.Count,
        };
    }

    /// <summary>
    /// Whether this table loses a column the desired state no longer declares —
    /// the destructive criterion, and the one signal here the core *gates* on
    /// rather than merely reports.
    ///
    /// Only for a table that exists on both sides. A table the desired state drops
    /// entirely is already destructive at the object level, and one it creates has
    /// nothing to lose; reporting either here would say the same thing twice or
    /// say it wrongly.
    ///
    /// The synthesizer emits <c>DROP COLUMN</c> in two places and this is
    /// deliberately only one of them. The other is a column that gains or changes
    /// a generation expression, which has no in-place form on the supported
    /// baseline: it is dropped and added back, and its new values are the new
    /// expression's output by definition. That is a replacement, not a loss, and
    /// <c>SCHEMORPH107</c> already describes it. Gating it would refuse a change
    /// nobody loses anything to. Judged on the model rather than the emitted text,
    /// so the distinction is proven rather than pattern-matched.
    /// </summary>
    private static bool DropsColumn(PostgresTable? want, PostgresTable? have)
    {
        if (want is null || have is null || want.PartitionOf is not null) return false;   // a partition's columns are its parent's

        var declared = want.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);

        return have.Columns.Any(c => !declared.Contains(c.Name));
    }

    /// <summary>
    /// Whether this table loses an index the desired state no longer declares —
    /// the hazard <c>SCHEMORPH108</c> exists for. Not destructive and not gated:
    /// an index holds no data of its own, so nothing is unrecoverable. What
    /// changes is query cost, which the band says out loud rather than leaving to
    /// a reader who would otherwise infer "nothing at stake" from its silence.
    ///
    /// A redefinition — same name, different definition — is a drop and a create
    /// in the synthesizer, but the index survives the apply under that name, so it
    /// is not reported here. Only a name the desired state stopped declaring is.
    /// Nothing is reported for a table the desired state drops: its indexes go
    /// with it, and that plan entry is already destructive.
    /// </summary>
    private static bool DropsIndex(PostgresTable? want, PostgresTable? have)
    {
        if (want is null || have is null) return false;

        var declared = want.Indexes.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);

        return have.Indexes.Any(i => !declared.Contains(i.Name));
    }

    /// <summary>
    /// Whether this table has a column that must be dropped and added back rather
    /// than altered — the hazard <c>SCHEMORPH107</c> exists for: the table survives
    /// the apply and that one column's values do not, under a plan entry that reads
    /// as an ordinary in-place alter.
    ///
    /// One shape reaches this today: a column that gains a generation expression or
    /// changes the one it has, which has no in-place form on the supported baseline.
    /// The reverse — losing an expression — is performed in place and keeps every
    /// value, so it is deliberately not reported here.
    ///
    /// Judged on the model rather than on the emitted text, so it is proven rather
    /// than pattern-matched, and only for a column that exists on both sides: a
    /// generated column in a brand-new table replaces nothing.
    /// </summary>
    private static bool RecreatesColumn(PostgresTable? want, PostgresTable? have)
    {
        if (want is null || have is null || want.PartitionOf is not null) return false;   // a partition's columns are its parent's

        var live = have.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);

        return want.Columns.Any(c =>
            live.TryGetValue(c.Name, out var existing)
            && c.GeneratedAs is not null
            && (c.GeneratedAs != existing.GeneratedAs || c.GeneratedKind != existing.GeneratedKind));
    }

    /// <summary>
    /// Whether this table gains a NOT NULL column with nothing to fill it — the
    /// hazard <c>SCHEMORPH101</c> exists for: the statement fails outright on a
    /// table that already holds rows. Judged on the model rather than on the
    /// emitted text, so it is proven, not pattern-matched.
    ///
    /// Only for a table that already exists: the same column in a fresh
    /// <c>CREATE TABLE</c> is harmless, because there are no rows to violate it.
    /// Identity and generated columns are excluded — the engine supplies their
    /// values, so NOT NULL without a default is not a gap there.
    /// </summary>
    private static bool AddsNotNullWithoutDefault(PostgresTable? want, PostgresTable? have)
    {
        if (want is null || have is null || want.PartitionOf is not null) return false;   // a partition's columns are its parent's

        var existing = have.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);

        return want.Columns.Any(c =>
            !existing.Contains(c.Name)
            && c.NotNull
            && c.Default is null
            && c.Identity == PostgresIdentity.None
            && c.GeneratedAs is null);
    }

    /// <summary>
    /// The provider checking its own work: every change the comparison reported
    /// must be carried by at least one synthesized statement. The two halves reach
    /// their answers independently — the comparison over structural equality, the
    /// synthesizer over per-member differences — so a disagreement is possible in
    /// principle and must never be silent. Where it happens the apply would run
    /// nothing and still report the change as done, writing a success row into the
    /// audit trail for work that never happened; the plan would then come back
    /// unchanged on the next diff, forever.
    /// </summary>
    /// <summary>
    /// An overload the files no longer declare stays in the database because something other than a view
    /// in the target schema still uses it — the diff no longer describes the schema exactly, so it says so.
    /// </summary>
    /// <summary>
    /// <c>SCHEMORPH110</c>, one per table: the heaviest statement that holds a strong lock on a table that already
    /// exists while it rewrites, scans or indexes its rows — a warning, never a
    /// gate — nothing is lost; what it says is what a busy table goes through while the apply runs, and how to
    /// shorten it.
    /// </summary>
    internal static IEnumerable<RawMessage> LockWarnings(IReadOnlyList<DdlSynthesizer.Statement> statements, bool online)
        => statements
            .Where(s => s.Holds is not null)
            .GroupBy(s => s.ObjectName, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var heaviest = g.OrderByDescending(s => s.Holds!.BlocksReads)
                    .ThenByDescending(s => s.Holds!.Work.StartsWith("rewrites", StringComparison.Ordinal))
                    .First();
                var held = heaviest.Holds!;
                var waits = held.BlocksReads ? "reads and writes wait for it" : "writes wait for it";
                var shorter = held.Online && !online
                    ? " With --online this work moves after the commit, under a weaker lock."
                    : held.Online ? "" : " There is no online form of this statement.";
                return new RawMessage("Warning", "SCHEMORPH110",
                    $"{g.Key}: `{heaviest.Sql.TrimEnd(';')}` {held.Work} under {held.Lock} — {waits} until it ends; " +
                    $"the time grows with the table.{shorter} --lock-timeout bounds how long the apply waits for the lock itself.");
            });

    private static RawMessage KeptOverloadWarning(PostgresLiveProgrammables.KeptOverload kept) => new("Warning", "SCHEMORPH018",
        $"{kept.Signature} is no longer declared — its file declares other arguments — but is kept, because " +
        $"{string.Join(", ", kept.Dependents)} still uses it and would refuse the drop (2BP01). " +
        "Change what uses it to call the declared signature, apply, then diff again: the old overload is then planned as a drop.");

    internal static RawMessage? SynthesisGap(
        IReadOnlyList<RawChange> changes, IReadOnlyList<DdlSynthesizer.Statement> statements)
    {
        if (changes.Count == 0) return null;

        var carried = statements.Select(s => s.ObjectName).ToHashSet(StringComparer.Ordinal);
        var uncarried = changes
            .Where(c => !carried.Contains(c.ObjectName))
            .Select(c => $"{c.Operation} {c.ObjectType} {c.ObjectName}")
            .ToList();

        return uncarried.Count == 0
            ? null
            : new RawMessage("Error", "SCHEMORPH009",
                $"The comparison reported {uncarried.Count} change(s) that synthesis produced no " +
                $"statement for ({string.Join(", ", uncarried)}). Nothing was applied. This is a " +
                "disagreement inside the provider, not a fault in the desired state — please report it.");
    }

    /// <summary>
    /// The executable form — also what `diff` reports as the update script, so
    /// the reviewed text and the executed text are one artifact. SET LOCAL:
    /// embedded expression texts are unqualified (comparison-mode snapshots),
    /// and the setting must not outlive the transaction that needs it.
    /// </summary>
    private static string ComposeScript(
        string schema, IReadOnlyList<DdlSynthesizer.Statement> statements) =>
        $"CREATE SCHEMA IF NOT EXISTS {DesiredStateRenderer.Quote(schema)};\n" +
        $"SET LOCAL search_path TO {DesiredStateRenderer.Quote(schema)};\n" +
        string.Join("\n", statements.Select(s => s.Sql));

    private static (IReadOnlyList<PostgresTable> Desired, IReadOnlyList<PostgresTable> Live) MaskExclusions(
        IReadOnlyList<PostgresTable> desired, IReadOnlyList<PostgresTable> live,
        IReadOnlyList<RawChange> excluded, IReadOnlyList<RawChange> withoutDestructive)
    {
        if (excluded.Count == 0 && withoutDestructive.Count == 0) return (desired, live);

        var excludedNames = excluded.Select(c => c.ObjectName).ToHashSet(StringComparer.Ordinal);
        var keepColumnsOf = withoutDestructive.Select(c => c.ObjectName).ToHashSet(StringComparer.Ordinal);
        var liveByName = live.ToDictionary(t => t.Name, StringComparer.Ordinal);

        // An excluded Add vanishes from the desired side; an excluded Delete
        // vanishes from the live side; an excluded Change keeps the live shape
        // on the desired side. In every case: no statement is synthesized.
        // A change kept without its destructive part keeps only the columns it
        // would drop: the desired table gains them back, so no DROP COLUMN is
        // synthesized and everything else about the table still is.
        // A partition whose drop is excluded stays on both sides: what its parent gets has to reach it too.
        var maskedDesired = desired
            .Concat(live.Where(t => t.PartitionOf is not null && excludedNames.Contains(t.Name) && !desired.Any(d => d.Name == t.Name)))
            .Where(t => !(excludedNames.Contains(t.Name) && !liveByName.ContainsKey(t.Name)))
            .Select(t => excludedNames.Contains(t.Name) ? liveByName[t.Name]
                : keepColumnsOf.Contains(t.Name) ? WithUndeclaredColumnsKept(t, liveByName[t.Name])
                : t)
            .ToList();
        // A column kept on a partitioned table is kept with what its partitions say of it.
        var (asked, kept) = (new PartitionTree(desired), new PartitionTree(maskedDesired));
        maskedDesired = maskedDesired.Select(t => t.PartitionOf is null || !liveByName.TryGetValue(t.Name, out var have) ? t
            : t with
            {
                Columns = [.. t.Columns, .. have.Columns.Where(c => PartitionTree.ColumnOf(t, c.Name) is null
                    && PartitionTree.ColumnOf(kept.Root(t), c.Name) is not null
                    && PartitionTree.ColumnOf(asked.Root(t), c.Name) is null)],
            }).ToList();
        var maskedLive = live
            .Where(t => !excludedNames.Contains(t.Name) || maskedDesired.Any(d => d.Name == t.Name))
            .ToList();

        return (maskedDesired, maskedLive);
    }

    private static PostgresTable WithUndeclaredColumnsKept(PostgresTable want, PostgresTable have)
    {
        var declared = want.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return want with { Columns = [.. want.Columns, .. have.Columns.Where(c => !declared.Contains(c.Name))] };
    }

    /// <summary>P4: dialect judgment delegated to <see cref="PostgresMigrationLinter"/>.</summary>
    public Task<IReadOnlyList<MigrationLintSignal>> LintMigrationScriptAsync(
        string scriptText, CancellationToken cancellationToken = default)
        => Task.FromResult(PostgresMigrationLinter.Lint(scriptText));
}
