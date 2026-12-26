using Schemorph.Core.Ledger;
using Schemorph.Core.Planning;

namespace Schemorph.Core.Providers;

/// <summary>
/// The provider boundary (ADR-0003): inspect, compare, execute, dialect knowledge.
/// Deliberately minimal and behavioral — it specifies what a provider does,
/// never how schemas are modeled internally. Provider-raw results are expressed
/// in Schemorph's own terms; engine types (e.g. DacFx) must not leak through.
/// </summary>
public interface IDatabaseProvider
{
    /// <summary>Stable provider id, e.g. "sqlserver".</summary>
    string Name { get; }

    /// <summary>
    /// The declared surface: capability lines plus the apply-atomicity
    /// guarantee (ADR-0004 addendum). The canonical source for the CLI
    /// manifest's provider block and the plan envelope's <c>atomicity</c>
    /// field; anything absent from it must refuse with
    /// <see cref="UnsupportedByProviderException"/>.
    /// </summary>
    ProviderCapabilities Capabilities { get; }

    /// <summary>
    /// Read a live database into rendered desired-state files (relative path +
    /// content, conventional kind layout). Rendering only — the caller chooses
    /// the sink (disk via InspectOperation, MCP resource, ...).
    /// </summary>
    Task<InspectResult> InspectAsync(InspectRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Load and classify a desired-state directory (dialect knowledge: what is a
    /// model file vs a deploy script / seed DML). Loaded ONCE per operation and
    /// passed back into compare/apply/analyze, so a single operation never
    /// re-reads or re-parses the directory.
    /// </summary>
    Task<IDesiredState> LoadDesiredStateAsync(string desiredStateDirectory, CancellationToken cancellationToken = default);

    /// <summary>Compare desired state against a live database → raw structural changes.</summary>
    Task<CompareResult> CompareAsync(CompareRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the rows that break each rule, in the order given. It only reads. A rule whose query fails — it needs a
    /// column the plan has not added yet — is answered with the reason, and the others are still counted.
    /// <paramref name="session"/> is the simulation the comparison read through, when there was one.
    /// </summary>
    Task<IReadOnlyList<RowCheck>> CountRowsAsync(
        string connectionString, IReadOnlyList<RowRule> rules, IApplySession? session = null, CancellationToken cancellationToken = default)
        => throw new UnsupportedByProviderException(Name, "counting the rows that break a rule");

    /// <summary>
    /// Opens the apply-unit transaction boundary this provider's
    /// <see cref="ProviderCapabilities.Atomicity"/> promises, or null when it
    /// promises none (a <see cref="ApplyAtomicity.Partial"/> provider never
    /// returns one). The core opens this once per apply, before the first
    /// execution call, and threads it through every <see cref="ApplyAsync"/>/
    /// <see cref="ExecuteScriptAsync"/> call that follows in the same apply.
    /// <paramref name="options"/> carries what the caller asked of that transaction
    /// (<see cref="ApplySessionOptions"/>); null asks for nothing.
    /// </summary>
    Task<IApplySession?> BeginApplySessionAsync(string connectionString, ApplySessionOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the lock that lets one apply at a time work on what this connection targets, and holds it until the
    /// returned value is disposed. The core takes it before it reads the history and keeps it past the last stage:
    /// which run-once scripts are pending is only true for as long as no other apply can run them. The lock belongs
    /// to a connection of its own, so it ends with the process if the process dies, and it stops nothing but another
    /// apply. Waiting goes through <see cref="ApplyLock.WaitAsync"/>, which also says why.
    /// </summary>
    Task<IAsyncDisposable> AcquireApplyLockAsync(
        string connectionString, TimeSpan? timeout = null, Action? onWaiting = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a transaction that is never committed, for a read-only operation that has to plan as of
    /// after something it must not keep: <c>diff</c> runs the pending pre-stage scripts in it, reads
    /// through it (<see cref="CompareRequest.Session"/> and the <c>session</c> parameters below), and
    /// disposes it, which rolls everything back. It writes nothing durable — unlike
    /// <see cref="BeginApplySessionAsync"/>, which may bootstrap. Null when the provider cannot
    /// simulate that way (its DDL is not transactional, or its comparison cannot read through a
    /// transaction) — the default.
    /// </summary>
    Task<IApplySession?> BeginSimulationAsync(string connectionString, CancellationToken cancellationToken = default)
        => Task.FromResult<IApplySession?>(null);

    /// <summary>
    /// Apply desired state to the target database. <paramref name="includeChange"/>
    /// is the core's policy hook: the provider mechanically applies exactly the
    /// changes the core includes (destructive gating, self-exclusion, ...) — and,
    /// for a change answered <see cref="ChangeInclusion.IncludeWithoutDestructive"/>,
    /// exactly its <see cref="ChangeScript.RemainderSql"/>. It is
    /// handed the change's <see cref="ChangeScript"/> alongside the change itself,
    /// because a <see cref="RawChange"/> is three strings — object, type, operation
    /// — and the destructive criterion is about what the change *does to data*,
    /// which lives one level below that. The provider passes the same attribution
    /// it announces through <paramref name="onChangesComputed"/>, so the gate here
    /// and the gate the plan was built with judge identical input; null when the
    /// change has no attributed slice.
    /// <paramref name="onChangesComputed"/> fires before anything executes, with
    /// the comparison the apply will carry out — from the same session, so a plan
    /// shown through it cannot race a second comparison. It carries the compare
    /// shape rather than a bare change list because the plan built from it must
    /// account for everything the apply will do, including the re-definitions a
    /// column change invalidates. (It does not carry the update script: DacFx
    /// treats generating the script and publishing as alternative actions on one
    /// comparison.)
    /// </summary>
    Task<ApplyResult> ApplyAsync(
        ApplyRequest request,
        Func<RawChange, ChangeScript?, ChangeInclusion> includeChange,
        Action<CompareResult>? onChangesComputed = null,
        IApplySession? session = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs one statement of the online stage (ADR-0009) on a connection of its own, outside any
    /// transaction, so it commits by itself - after the apply's session has committed. A statement that
    /// fails throws and leaves everything before it as it was; deciding what to do next (stop, report the
    /// stage, record the ledger) is the caller's. <paramref name="lockTimeout"/>, when given, bounds the
    /// wait for a lock for this statement alone. No time limit is put on the statement itself: a build over
    /// a large table is expected to run for a long time. The default refuses, for a provider that never
    /// plans the stage (<see cref="ProviderCapabilities.SupportsOnlineStage"/>).
    /// </summary>
    Task ExecuteOnlineStepAsync(
        string connectionString, OnlineStep step, TimeSpan? lockTimeout = null, CancellationToken cancellationToken = default)
        => throw new UnsupportedByProviderException(Name, "the online stage",
            supported: "the online stage on providers that can run a statement outside the apply's transaction");

    /// <summary>
    /// Execute a SQL script (dialect knowledge: batch separators, transactions).
    /// Runs all batches in one transaction where the database allows.
    /// </summary>
    Task ExecuteScriptAsync(string connectionString, string script, IApplySession? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Execute a SQL script and record the given ledger entries in the SAME
    /// transaction (ADR-0004): either the script ran and is recorded, or neither
    /// happened. The caller must have initialized the ledger beforehand.
    /// </summary>
    Task ExecuteScriptAsync(string connectionString, string script, IReadOnlyList<LedgerEntry> ledgerEntries, IApplySession? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-define one programmable object (ADR-0002 strategy 2): its
    /// <see cref="ProgrammableObjectInfo.ApplyScript"/> and the given ledger
    /// entries in one transaction, as the atomic
    /// <see cref="ExecuteScriptAsync(string, string, IReadOnlyList{LedgerEntry}, IApplySession?, CancellationToken)"/>
    /// runs them. A view is then read once — every column of every row —
    /// before that transaction ends: a definition that compiles but fails on
    /// the rows already there (a cast the values overflow, a division by
    /// zero, a conversion a value refuses) fails its own re-definition, which
    /// rolls back and leaves the previous definition in place, instead of
    /// every query that reads the view afterwards. Nothing else checks this:
    /// the definition is valid, and only the data says otherwise.
    /// </summary>
    Task RedefineAsync(string connectionString, ProgrammableObjectInfo obj, IReadOnlyList<LedgerEntry> ledgerEntries, IApplySession? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Analyze the desired state's programmable objects (ADR-0002 strategy 2):
    /// which objects exist, which file defines each, an idempotent apply script
    /// (dialect knowledge: CREATE OR ALTER), and dependencies within the set.
    /// Ordering and checksum policy stay in the core.
    /// </summary>
    Task<ProgrammableAnalysis> AnalyzeProgrammablesAsync(IDesiredState desiredState, CancellationToken cancellationToken = default);

    /// <summary>
    /// Of the given desired-state programmable objects, the subset whose live
    /// database definition already matches its file — dialect knowledge: where
    /// definitions are stored, batch separators, idempotent-syntax equivalence
    /// (CREATE OR ALTER vs CREATE). Brownfield reconciliation (ADR-0002 addendum):
    /// lets the core adopt a database it did not build without redefining what
    /// already matches. Objects absent from the database never match; when in
    /// doubt, a provider must report no match (the safe fallback is one
    /// idempotent redefinition).
    /// </summary>
    Task<IReadOnlyList<ProgrammableObjectInfo>> FilterMatchingLiveDefinitionsAsync(
        string connectionString, IReadOnlyList<ProgrammableObjectInfo> objects, CancellationToken cancellationToken = default,
        IApplySession? session = null);

    /// <summary>
    /// Of the given desired-state programmable objects, the subset that exists
    /// in the live database at all — by name and kind, whatever its definition.
    /// The core asks this for objects whose file checksum matches the last
    /// applied one: the checksum sees the file and the ledger, never the
    /// database, so an object dropped since (by hand, by a CASCADE, by a
    /// partial restore) would otherwise stay "applied" forever while
    /// <c>status</c> reports no drift. A provider reports an object only when
    /// it positively found it in effect; one it cannot see, or that is switched
    /// off (a disabled trigger), counts as absent — the
    /// safe fallback is one idempotent redefinition, never a silent "still
    /// there".
    /// </summary>
    Task<IReadOnlyList<ProgrammableObjectInfo>> FilterExistingLiveAsync(
        string connectionString, IReadOnlyList<ProgrammableObjectInfo> objects, CancellationToken cancellationToken = default,
        IApplySession? session = null);

    /// <summary>
    /// Refines a programmable-object analysis against the live database — dialect
    /// knowledge that only a connection can supply, distinct from
    /// <see cref="AnalyzeProgrammablesAsync"/>'s offline classification. PostgreSQL
    /// uses this to decide, per view, whether <c>CREATE OR REPLACE VIEW</c> can
    /// express the file's current column list against what is live: when it
    /// cannot (a rename, reorder, retype, or removal — SQLSTATE 42P16), the
    /// object's <see cref="ProgrammableObjectInfo.ApplyScript"/> is replaced with
    /// a DROP+CREATE script when nothing depends on the view, or the analysis
    /// gains an <c>Error</c> message naming the object when something does
    /// (automatic CASCADE is not implemented — see docs/errors.md SCHEMORPH010).
    /// <paramref name="desiredState"/> is threaded through (rather than only the
    /// connection string) because the desired column list has to be computed
    /// against the desired *table* shape, not the live one — at <c>diff</c> time
    /// the live tables may not carry a column the view's query already depends
    /// on. A dialect with no such gap (T-SQL's <c>CREATE OR ALTER VIEW</c>)
    /// returns <paramref name="analysis"/> unchanged, which is why this has a
    /// default body rather than forcing every provider to implement a no-op.
    /// </summary>
    Task<ProgrammableAnalysis> RefineProgrammablesAsync(
        ProgrammableAnalysis analysis, IDesiredState desiredState, string connectionString,
        CancellationToken cancellationToken = default, IApplySession? session = null)
        => Task.FromResult(analysis);

    /// <summary>
    /// Safety-lint dialect judgment on a migration script: which risky
    /// constructs it provably contains. Conservative by contract — a script
    /// that cannot be parsed yields no signals (a missing warning is honest,
    /// a wrong one is not). Policy (codes, messages, gating) stays in the core.
    /// </summary>
    Task<IReadOnlyList<MigrationLintSignal>> LintMigrationScriptAsync(
        string scriptText, CancellationToken cancellationToken = default);

    /// <summary>
    /// Dialect knowledge about failures: when <paramref name="exception"/> is an
    /// error this provider's database engine raised, the engine's code and message,
    /// plus a translation into what to do next where the provider has one. Null for
    /// anything that is not an engine error (a bug, a cancelled token, a missing
    /// file), which the caller reports as it always has. The core and the CLI call
    /// this at every boundary where a failure reaches the user, so an engine error
    /// is described the same way whichever stage raised it — declarative publish,
    /// re-definition, migration, or comparison. Only the exception itself is judged:
    /// <see cref="EngineErrors.Find"/> is what walks inner exceptions.
    /// </summary>
    EngineError? DescribeEngineError(Exception exception) => null;

    /// <summary>
    /// What to say in place of <paramref name="exception"/>'s own message when it is this provider's driver giving up on a
    /// statement that ran past its command timeout, and the driver's words do not say so. No engine raised it, so it has no
    /// code and is no <see cref="EngineError"/>. Null for anything else. Only the exception itself is judged, as in
    /// <see cref="DescribeEngineError"/>; <see cref="EngineErrors.TextOf"/> walks inner exceptions.
    /// </summary>
    string? DescribeCommandTimeout(Exception exception) => null;
}

/// <summary>
/// The core's verdict on one change, handed to the provider at apply time
/// (<see cref="IDatabaseProvider.ApplyAsync"/>) — the same verdict the plan was built with.
/// </summary>
public enum ChangeInclusion
{
    /// <summary>Carry the change out in full.</summary>
    Include,
    /// <summary>Carry out nothing of it.</summary>
    Exclude,
    /// <summary>
    /// Carry out the change without its data-losing statements
    /// (<see cref="ChangeScript.DestructiveSql"/>): exactly <see cref="ChangeScript.RemainderSql"/>.
    /// Only ever answered for a change whose provider separated the two — a provider that
    /// never reports <see cref="ChangeScript.DestructiveSql"/> never receives it.
    /// </summary>
    IncludeWithoutDestructive,
}

/// <summary>Provably-present risky constructs in a migration script (dialect judgment).</summary>
public enum MigrationLintSignal
{
    /// <summary>TRUNCATE TABLE — bulk, minimally-logged, not row-recoverable.</summary>
    Truncate,
    /// <summary>UPDATE without a WHERE clause — rewrites every row.</summary>
    UnfilteredUpdate,
    /// <summary>DELETE without a WHERE clause — removes every row.</summary>
    UnfilteredDelete,
    /// <summary>GRANT / REVOKE / DENY — permission changes riding a migration.</summary>
    PermissionChange,
    /// <summary>
    /// A construct that cannot run inside a transaction (e.g. PostgreSQL's
    /// <c>CREATE INDEX CONCURRENTLY</c>). Only fatal when the provider's
    /// apply is one transaction it owns (<see cref="ApplyAtomicity.Transactional"/>)
    /// — a <see cref="ApplyAtomicity.Partial"/> provider already runs each
    /// migration script in its own transaction, so this never applies there.
    /// </summary>
    NonTransactional,
}

/// <summary>
/// A desired-state directory, loaded and classified once by its provider
/// (<see cref="IDatabaseProvider.LoadDesiredStateAsync"/>) and passed back into
/// compare/apply/analyze — one load (file I/O + classification parse) serves
/// every step of an operation. Opaque above the boundary: only the
/// classification outcome is visible, never how the provider models the files.
/// A state with <see cref="Errors"/> must not be passed onward; callers fail
/// their operation first (providers throw if one slips through).
/// </summary>
public interface IDesiredState
{
    /// <summary>
    /// Classification skip warnings (deploy scripts, seed DML) — the caller
    /// surfaces them exactly once per operation, on the plan/apply messages.
    /// </summary>
    IReadOnlyList<RawMessage> Warnings { get; }

    /// <summary>Load/classification errors (e.g. an unparseable model file), file-attributed.</summary>
    IReadOnlyList<RawMessage> Errors { get; }
}

public sealed record InspectRequest(string ConnectionString);

/// <summary>One rendered desired-state file, e.g. ("tables/dbo.Orders.sql", "CREATE TABLE ...").</summary>
public sealed record DesiredStateFile(string RelativePath, string Content)
{
    // A FIXED set — deliberately not Path.GetInvalidFileNameChars(), which is
    // platform-dependent (on Linux it is only '/' and NUL). A desired-state
    // tree is checked out across operating systems, so the same database must
    // render the same file names everywhere; the strictest common denominator
    // is the Windows set.
    private static readonly char[] InvalidChars =
        { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    /// <summary>
    /// An object name as a usable file-name segment. Database identifiers admit
    /// characters no file system does (<c>we"ird</c>, <c>a/b</c>, quoted
    /// mixed-case with separators), and every provider that renders inspect
    /// output hits the same wall — so the rule lives here once. Offending
    /// characters become <c>_</c>, and a sanitized name carries a short content
    /// hash of the original so two different identifiers can never collapse
    /// into the same file. Names that are already clean pass through verbatim.
    /// </summary>
    public static string SafeSegment(string objectName)
    {
        var sanitized = new string(objectName
            .Select(c => Array.IndexOf(InvalidChars, c) >= 0 || char.IsControl(c) ? '_' : c)
            .ToArray())
            .TrimEnd(' ', '.');

        return sanitized == objectName
            ? objectName
            : $"{(sanitized.Length == 0 ? "object" : sanitized)}-{ContentChecksum.Compute(objectName)[..8]}";
    }
}

public sealed record InspectResult(IReadOnlyList<DesiredStateFile> Files);

/// <summary>
/// Version of the desired-state SQL rendering contract every provider's inspect
/// renderer follows — the kind-subdirectory layout, one file per object,
/// <see cref="DesiredStateFile.SafeSegment"/> name sanitization, and per-provider
/// statement shape (docs/desired-state-format.md is the single source of truth,
/// mirroring how docs/plan-format.md documents <c>Plan.CurrentFormatVersion</c>).
/// </summary>
/// <remarks>
/// Independent of the product version and of <c>Plan.CurrentFormatVersion</c> — this
/// versions the *file tree* `inspect --out` writes (and `schemorph://schema` renders
/// identically), not the change plan. Exposed on the CLI manifest
/// (<c>desiredStateFormatVersion</c>) so a consumer diffing its own copy of rendered
/// output against a fresh inspect — the mechanism for answering "does my ORM model
/// match the deployed schema" — can detect a rendering-rule change across a Schemorph
/// upgrade instead of misreading it as schema drift.
/// </remarks>
public static class DesiredStateFormat
{
    // 1.0: initial documented contract — kind subdirectories (tables/views/procedures/
    // functions/triggers), one file per object, DesiredStateFile.SafeSegment name
    // sanitization, every identifier quoted, constraints/indexes folded into their
    // table's file, statements end with ";\n".
    // 1.1: PostgreSQL also writes views, functions, procedures and triggers, each as the
    // engine's own reconstruction; a routine name with several overloads gets a file per
    // overload, named {name}({identity arguments}).
    // 1.2: PostgreSQL table files end their lines with LF on every system (CRLF on Windows before).
    // 1.3: PostgreSQL tables carry a column's COLLATE and UNLOGGED; a disabled trigger, and a foreign
    // key whose triggers are disabled, are marked with a comment.
    public const string CurrentVersion = "1.3";
}

/// <param name="Session">
/// A session the comparison reads the live database through, so it sees what that session has
/// already executed (a pre-stage script) — null reads the committed state on a connection of its own.
/// A provider that cannot read through a session never receives one: it returns no simulation and
/// does not support an apply session that runs anything before the comparison.
/// </param>
/// <param name="WithholdColumnDrops">
/// Compare as the plan of a run that does not enable destructive changes would: a column the desired
/// state no longer declares is not dropped, and the rest of the comparison — the table's other changes,
/// and everything that depends on the table — is reported as if the column were still declared. A
/// provider that can only publish a table's change whole, so that withholding the drop would withhold
/// everything beside it, answers this by keeping the column in the comparison and reporting what it kept
/// (<see cref="CompareResult.WithheldColumnDrops"/>); a provider that can already separate the drop
/// (<see cref="ChangeScript.DestructiveSql"/>) ignores the flag. False reports every drop.
/// </param>
/// <param name="Online">
/// Plan the apply's <c>online</c> stage (ADR-0009): the work that cannot join the apply's transaction is
/// moved out of the transactional script into <see cref="CompareResult.OnlineSteps"/>. False — the default,
/// and what every provider without <see cref="ProviderCapabilities.SupportsOnlineStage"/> must be given —
/// plans exactly what it always did. Never chosen from the live database's size or statistics: the plan has
/// to be the same whenever it is computed.
/// </param>
public sealed record CompareRequest(
    IDesiredState DesiredState, string ConnectionString, IApplySession? Session = null,
    bool WithholdColumnDrops = false, bool Online = false);

/// <summary>
/// One statement of the <c>online</c> stage: it runs after the transactional stages have committed, on its
/// own, outside any transaction. The object it belongs to is named so the plan and a failure can say which
/// change it is part of.
/// </summary>
public sealed record OnlineStep(string ObjectName, string Sql);

/// <summary>
/// Provider-raw comparison output, in Schemorph terms (no engine types).
/// <paramref name="TablesWithColumnChanges"/>: tables where an existing column's
/// definition changes (type, nullability, collation) — not columns added or
/// dropped. A programmable object's text can be byte-identical across such a
/// change while its meaning is not, so this is what strategy 2 needs in order to
/// invalidate what depends on it (see <see cref="ProgrammableObjectInfo.DependsOnTables"/>).
/// </summary>
/// <paramref name="ProgrammablesDroppedFirst"/>: declared programmable objects the
/// declarative script itself drops before its other statements, because the engine refuses
/// those statements while the object exists (PostgreSQL: a view reading a column being
/// dropped). Strategy 2 must re-create each of them, whatever its checksum says.
/// <paramref name="ExclusionDependencies"/>: for a change the engine can withhold only
/// together with others, those others by object name — the changes that depend on it while
/// they run (SQL Server: a foreign key added to another table depends on the table it
/// references, so the engine will not leave that table's change out while the key is in).
/// Withholding the change means withholding them too (<see cref="Planning.PlanBuilder.Withheld"/>);
/// a change absent from the map is withheld by itself. Null when the provider withholds every
/// change independently.
/// <paramref name="WithheldColumnDrops"/>: the column drops this comparison does not contain because
/// it was asked to keep them out (<see cref="CompareRequest.WithholdColumnDrops"/>). The update
/// script and the changes are those of the comparison with the columns kept, so none of them mentions
/// the drop; this is what lets the plan still say it was withheld, and what it would have run.
public sealed record CompareResult(
    IReadOnlyList<RawChange> Changes,
    IReadOnlyList<RawMessage> Messages,
    string? UpdateScript,
    IReadOnlyList<ChangeScript>? ChangeScripts = null,
    IReadOnlyList<string>? TablesWithColumnChanges = null,
    IReadOnlyList<string>? ProgrammablesDroppedFirst = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? ExclusionDependencies = null,
    IReadOnlyList<WithheldColumnDrop>? WithheldColumnDrops = null,
    IReadOnlyList<OnlineStep>? OnlineSteps = null)
{
    /// <summary>
    /// The constraints this comparison would have the engine check against rows already there. Always filled in, and never
    /// run by the comparison: reading every row is what the caller asks for (<see cref="IDatabaseProvider.CountRowsAsync"/>).
    /// </summary>
    public IReadOnlyList<RowRule> RowRules { get; init; } = Array.Empty<RowRule>();
}

/// <summary>
/// The columns of one table that the comparison kept instead of dropping.
/// <paramref name="Statements"/> is the dialect's own text for the drop, as the plan shows it to the
/// reviewer — what enabling destructive changes would run.
/// </summary>
public sealed record WithheldColumnDrop(string ObjectName, IReadOnlyList<string> Columns, string Statements);

/// <summary>
/// The slice of the update script attributable to one change (plan explanations):
/// descriptive only — what executes is always the whole update script. Absent
/// whenever attribution is not certain; a missing slice is honest, a wrong one
/// is not. <paramref name="Rebuild"/>: the engine cannot alter in place and
/// rebuilds the object (new table, rows copied, old dropped, renamed).
/// <paramref name="AddsNotNullWithoutDefault"/>: the slice adds a NOT NULL
/// column with no default — fails on any table that already holds rows
/// (dialect judgment; false whenever it cannot be proven).
/// <paramref name="RecreatesColumn"/>: the change re-creates a column instead of
/// altering it, so that column's current values do not survive the apply while
/// the table around it does — a table-level plan entry that reads as an ordinary
/// alter, which is exactly why it needs saying (dialect judgment; false whenever
/// it cannot be proven).
/// <paramref name="DropsColumn"/>: the change removes a column the desired state
/// no longer declares. Unlike every other signal here this one is not only
/// described but *gated* — its rows are gone and nothing recomputes them, which
/// is the destructive criterion itself. Distinct from
/// <paramref name="RecreatesColumn"/> deliberately: a re-created column's values
/// are the new definition's output, so they are replaced rather than lost.
/// <paramref name="DropsIndex"/>: the change removes an index the desired state
/// no longer declares. Not destructive — an index holds no data of its own — but
/// the queries it answered fall back to a scan, so it is a cost the reviewer is
/// changing rather than one they are keeping.
/// <paramref name="StatementCount"/>: how many statements <see cref="Sql"/>
/// executes. Computed by the provider that built <see cref="Sql"/> — dialect
/// knowledge stays there instead of core re-parsing attributed text. Defaults
/// to 1 (the common case: one object, one statement).
/// <paramref name="DestructiveSql"/>: the statements of <see cref="Sql"/> that
/// <see cref="DropsColumn"/> is about — the ones that lose data — when the provider
/// can separate them from the rest of the change. <paramref name="RemainderSql"/> is
/// that rest, what runs when the destructive statements are withheld, and
/// <paramref name="RemainderStatementCount"/> counts it. Separating them is what
/// lets a gated column drop withhold only itself: without it, one removed column
/// holds back every other change to its table — an added column included — because
/// the gate can only answer for the whole object. Both null whenever the provider
/// cannot prove the split, or nothing would remain; the change is then gated whole,
/// as before. A dialect judgment like every other signal here.
/// <paramref name="AddsColumn"/>: the change adds a column the live table does not
/// have. Beside a column drop that is the shape a column rename takes, and once the
/// drop can be withheld alone the addition runs by itself — so the plan has to be
/// able to say so.
/// </summary>
public sealed record ChangeScript(
    string ObjectName,
    string Sql,
    bool Rebuild,
    bool AddsNotNullWithoutDefault = false,
    bool RecreatesColumn = false,
    bool DropsColumn = false,
    bool DropsIndex = false,
    int StatementCount = 1,
    string? DestructiveSql = null,
    string? RemainderSql = null,
    int RemainderStatementCount = 0,
    bool AddsColumn = false);

public sealed record RawChange(string Operation, string ObjectType, string ObjectName);

/// <param name="Engine">
/// The engine error behind the message, when the message reports one — so the error envelope
/// carries the same machine-readable code and translation flag whichever stage the engine
/// error surfaced in (docs/errors.md, "Engine errors").
/// </param>
public sealed record RawMessage(
    string Severity, string Code, string Text,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    EngineErrorInfo? Engine = null);

/// <summary>One desired-state programmable object, in Schemorph terms.</summary>
/// <param name="FileText">
/// The defining file's text at load time. Checksums and live-definition
/// matching judge THIS snapshot — the one the apply script was derived from —
/// so what is recorded is always what actually ran, never a later re-read.
/// </param>
/// <param name="ApplyScript">
/// Idempotent re-definition script — each provider's own native idempotent
/// form of the file (SQL Server: a <c>CREATE OR ALTER</c> rewrite; PostgreSQL:
/// a <c>CREATE OR REPLACE</c> rewrite).
/// </param>
/// <param name="DependsOn">Names of other programmable objects this one references.</param>
/// <param name="DependsOnTables">
/// Tables this object reads, directly or through a referenced column. Its own
/// text says nothing about their column types, yet its meaning depends on them —
/// which is why a column change there must invalidate this object even when its
/// file has not moved.
/// </param>
/// <param name="RiskOverride">
/// Replaces the redefine strategy's default <see cref="RiskLevel.Safe"/>
/// judgment when a provider's idempotent form is not unconditionally safe for
/// this object type: PostgreSQL's
/// <c>CREATE OR REPLACE VIEW</c> rejects renaming, reordering, or retyping an
/// existing output column — it can only append — so a view redefinition is
/// <see cref="RiskLevel.Warning"/> there even though the statement count and
/// re-definition mechanics are otherwise identical to a function's. Null
/// (the default) keeps the strategy's original judgment: every dialect that
/// has no such restriction (T-SQL's <c>CREATE OR ALTER VIEW</c> among them)
/// reports nothing here and stays <see cref="RiskLevel.Safe"/>.
/// </param>
/// <param name="RiskNote">
/// Provider-authored prose appended to the plan explanation when
/// <see cref="RiskOverride"/> is set — the specific reason a human reviewing
/// the plan should not trust the generic redefine explanation alone. Null
/// whenever <see cref="RiskOverride"/> is.
/// </param>
/// <param name="StatementCount">
/// How many statements <see cref="ApplyScript"/> executes. Every provider's
/// idempotent form (<c>CREATE OR ALTER</c> / <c>CREATE OR REPLACE</c>) is one
/// statement, hence the default — the one documented exception is PostgreSQL's
/// DROP+CREATE fallback (<see cref="RiskOverride"/>'s view case), which is two.
/// </param>
public sealed record ProgrammableObjectInfo(
    string ObjectName,
    string ObjectType,
    string FilePath,
    string FileText,
    string ApplyScript,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string>? DependsOnTables = null,
    RiskLevel? RiskOverride = null,
    string? RiskNote = null,
    int StatementCount = 1);

public sealed record ProgrammableAnalysis(
    IReadOnlyList<ProgrammableObjectInfo> Objects,
    IReadOnlyList<RawMessage> Messages)
{
    /// <summary>
    /// Declared objects another object's re-definition drops on its way (PostgreSQL: the
    /// views reading a view that must be dropped and created again). Strategy 2 re-creates
    /// each of them after the object that dropped them, whatever its checksum says — the
    /// same as <see cref="CompareResult.ProgrammablesDroppedFirst"/>, from the other stage.
    /// </summary>
    public IReadOnlyList<string>? DroppedByRedefine { get; init; }
}

/// <param name="WithholdColumnDrops">See <see cref="CompareRequest.WithholdColumnDrops"/>.</param>
/// <param name="Online">See <see cref="CompareRequest.Online"/>. The statements it moves out are returned in <see cref="ApplyResult.OnlineSteps"/> — not run by the call.</param>
public sealed record ApplyRequest(
    IDesiredState DesiredState, string ConnectionString, bool WithholdColumnDrops = false, bool Online = false);

public sealed record ApplyResult(
    bool Success,
    IReadOnlyList<RawChange> AppliedChanges,
    IReadOnlyList<RawChange> ExcludedChanges,
    IReadOnlyList<RawMessage> Messages)
{
    /// <summary>
    /// When the publish failed because the database engine rejected a statement: that
    /// error, as <see cref="IDatabaseProvider.DescribeEngineError"/> would describe it.
    /// Its text is already among <see cref="Messages"/>; this is what lets the error
    /// envelope say which engine code it was and whether it was translated.
    /// </summary>
    public EngineError? Engine { get; init; }

    /// <summary>
    /// The <c>online</c> stage's statements for what this apply included (<see cref="ApplyRequest.Online"/>),
    /// in the order they run — empty otherwise. The call has executed only the transactional script; running
    /// these is the caller's step, after the session has committed.
    /// </summary>
    public IReadOnlyList<OnlineStep> OnlineSteps { get; init; } = Array.Empty<OnlineStep>();
}
