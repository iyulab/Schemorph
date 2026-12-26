using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Dac;
using Microsoft.SqlServer.Dac.Compare;
using Microsoft.SqlServer.Dac.Model;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;
using Index = Microsoft.SqlServer.Dac.Model.Index;

namespace Schemorph.Provider.SqlServer;

/// <summary>
/// SQL Server provider backed by DacFx (ADR-0001).
/// Compare/apply pipeline (validated in Phase 0, spikes/dacfx-headless):
///   desired-state .sql files → TSqlModel → temp dacpac
///   → SchemaComparison(dacpac source, database target) → raw changes / publish.
/// The provider reports and applies *mechanically*; risk policy (destructive
/// gating, self-exclusion) is injected by the core via the include hook.
/// </summary>
public sealed class SqlServerProvider : IDatabaseProvider
{
    // TODO(schemorph.json): make the model version configurable per project.
    private const SqlServerVersion ModelVersion = SqlServerVersion.Sql150;

    public const string ProviderName = "sqlserver";

    public string Name => ProviderName;

    /// <summary>
    /// The full capability surface — this provider declares the whole vocabulary
    /// (<see cref="CapabilityVocabulary.All"/>), which is what makes that list the
    /// parity yardstick a second provider grows toward (one line per slice: when
    /// this provider adds a capability, it adds it to the vocabulary, not just
    /// here). Atomicity is `partial` (ADR-0004 addendum): DacFx owns the publish
    /// connection, so stages commit independently and a failure leaves earlier
    /// stages applied.
    /// </summary>
    public ProviderCapabilities Capabilities { get; } = new(
        CapabilityVocabulary.All, ApplyAtomicity.Partial);

    public Task<InspectResult> InspectAsync(InspectRequest request, CancellationToken cancellationToken = default)
        => Task.Run(() => Inspect(request, cancellationToken), cancellationToken);

    public Task<IDesiredState> LoadDesiredStateAsync(string desiredStateDirectory, CancellationToken cancellationToken = default)
        => Task.Run<IDesiredState>(() => SqlServerDesiredState.Load(desiredStateDirectory), cancellationToken);

    public Task<CompareResult> CompareAsync(CompareRequest request, CancellationToken cancellationToken = default)
        => Task.Run(() => Compare(request, cancellationToken), cancellationToken);

    public Task<IApplySession?> BeginApplySessionAsync(string connectionString, ApplySessionOptions? options = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IApplySession?>(null);

    public Task<IAsyncDisposable> AcquireApplyLockAsync(
        string connectionString, TimeSpan? timeout = null, Action? onWaiting = null, CancellationToken cancellationToken = default)
        => SqlServerApplyLock.AcquireAsync(connectionString, timeout, onWaiting, cancellationToken);

    public Task<ApplyResult> ApplyAsync(ApplyRequest request, Func<RawChange, ChangeScript?, ChangeInclusion> includeChange, Action<CompareResult>? onChangesComputed = null, IApplySession? session = null, CancellationToken cancellationToken = default)
        => Task.Run(() => Apply(request, includeChange, onChangesComputed, cancellationToken), cancellationToken);

    public Task<ProgrammableAnalysis> AnalyzeProgrammablesAsync(IDesiredState desiredState, CancellationToken cancellationToken = default)
        => Task.Run(() => AnalyzeProgrammables(SqlServerDesiredState.From(desiredState)), cancellationToken);

    public async Task<IReadOnlyList<ProgrammableObjectInfo>> FilterMatchingLiveDefinitionsAsync(
        string connectionString, IReadOnlyList<ProgrammableObjectInfo> objects, CancellationToken cancellationToken = default,
        IApplySession? session = null)
    {
        if (objects.Count == 0) return Array.Empty<ProgrammableObjectInfo>();

        // sys.sql_modules stores the deployed batch text verbatim for every
        // programmable kind (views, procedures, functions, triggers).
        var live = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand("""
                SELECT s.name + '.' + o.name, m.definition
                FROM sys.sql_modules m
                JOIN sys.objects o ON o.object_id = m.object_id
                JOIN sys.schemas s ON s.schema_id = o.schema_id
                WHERE m.definition IS NOT NULL
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                live[reader.GetString(0)] = reader.GetString(1);
            }
        }

        return objects
            .Where(o => live.TryGetValue(o.ObjectName, out var definition)
                        && LiveDefinitionMatcher.Matches(o.FileText, definition))
            .ToList();
    }

    public async Task<IReadOnlyList<ProgrammableObjectInfo>> FilterExistingLiveAsync(
        string connectionString, IReadOnlyList<ProgrammableObjectInfo> objects, CancellationToken cancellationToken = default,
        IApplySession? session = null)
    {
        if (objects.Count == 0) return Array.Empty<ProgrammableObjectInfo>();

        // Every programmable kind this provider manages carries a module row
        // (views, procedures, functions, triggers) — the same join the
        // definition matcher reads, minus the definition text.
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand("""
                SELECT s.name + '.' + o.name
                FROM sys.sql_modules m
                JOIN sys.objects o ON o.object_id = m.object_id
                JOIN sys.schemas s ON s.schema_id = o.schema_id
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                live.Add(reader.GetString(0));
            }
        }

        return objects.Where(o => live.Contains(o.ObjectName)).ToList();
    }

    public Task<IReadOnlyList<MigrationLintSignal>> LintMigrationScriptAsync(
        string scriptText, CancellationToken cancellationToken = default)
        => Task.FromResult(MigrationScriptLinter.Lint(scriptText));

    public Task ExecuteScriptAsync(string connectionString, string script, IApplySession? session = null, CancellationToken cancellationToken = default)
        => ExecuteScriptAsync(connectionString, script, Array.Empty<Schemorph.Core.Ledger.LedgerEntry>(), session, cancellationToken);

    /// <summary>
    /// A <see cref="SqlException"/> carrying a server error number is the engine rejecting a
    /// statement. No translations are curated for SQL Server, so the description is the
    /// engine's number and message, marked untranslated wherever it is shown. A client-side
    /// failure (no server answered) carries number 0 and is not described here.
    /// </summary>
    public EngineError? DescribeEngineError(Exception exception)
        => exception is SqlException { Number: not 0 } sql
            ? new EngineError($"Msg {sql.Number}", sql.Message, SqlServerErrorHints.TryGet(sql.Number))
            : null;

    /// <summary>DacFx's relay of a server error: <c>SQL72014</c> whose text names the server's <c>Msg N</c>.</summary>
    private static readonly System.Text.RegularExpressions.Regex RelayedMsgNumber =
        new(@"\bMsg (-?\d+),", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The frame DacFx wraps a relayed server error in — <c>… Msg N, Level L, State S, Line X</c> — followed by
    /// the server's own text.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex RelayFrame =
        new(@"\bMsg -?\d+, Level \d+, State \d+, Line \d+\s+(?<text>.+)$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Singleline);

    /// <summary>
    /// The server error a DacFx publish message relays, coded and translated by the server's own
    /// number (the same code and hint <see cref="DescribeEngineError"/> gives a
    /// <see cref="SqlException"/>), or null for DacFx's own messages. The message is the server's
    /// text without the relay's frame, which names the data provider and a severity, state and line
    /// of a script the reader never sees; a frame this does not recognize is kept whole.
    /// </summary>
    internal static EngineError? RelayedServerError(string code, string message)
    {
        if (code != "SQL72014" || RelayedMsgNumber.Match(message) is not { Success: true } match) return null;
        var number = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var text = RelayFrame.Match(message) is { Success: true } frame ? frame.Groups["text"].Value.Trim() : message;
        return new EngineError($"Msg {number}", text, SqlServerErrorHints.TryGet(number));
    }

    public Task ExecuteScriptAsync(
        string connectionString, string script,
        IReadOnlyList<Schemorph.Core.Ledger.LedgerEntry> ledgerEntries, IApplySession? session = null, CancellationToken cancellationToken = default)
        => ExecuteBatchesAsync(connectionString, SqlBatchSplitter.Split(script), ledgerEntries, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>
    /// A view's read is one more batch after its definition, in the definition's own transaction — this provider
    /// declares Partial, so each re-definition commits on its own and a failed read rolls back that view alone.
    /// </remarks>
    public Task RedefineAsync(
        string connectionString, ProgrammableObjectInfo obj,
        IReadOnlyList<Schemorph.Core.Ledger.LedgerEntry> ledgerEntries, IApplySession? session = null, CancellationToken cancellationToken = default)
    {
        var batches = SqlBatchSplitter.Split(obj.ApplyScript);
        return ExecuteBatchesAsync(connectionString,
            string.Equals(obj.ObjectType, "View", StringComparison.OrdinalIgnoreCase)
                ? batches.Append(SqlServerViewRead.Script(obj.ObjectName))
                : batches,
            ledgerEntries, cancellationToken);
    }

    /// <inheritdoc/>
    public Task ExecuteOnlineStepAsync(
        string connectionString, OnlineStep step, TimeSpan? lockTimeout = null, CancellationToken cancellationToken = default)
        => ExecuteBatchesAsync(connectionString, [step.Sql], [], cancellationToken);

    private static void ExecuteStatement(string connectionString, string sql)
    {
        using var connection = new SqlConnection(SqlServerCommandTimeout.ForWork(connectionString));
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static async Task ExecuteBatchesAsync(
        string connectionString, IEnumerable<string> batches,
        IReadOnlyList<Schemorph.Core.Ledger.LedgerEntry> ledgerEntries, CancellationToken cancellationToken)
    {
        // No session here — this provider declares Partial and never hands one
        // out, so every stage keeps opening its own connection+transaction.
        await using var connection = new SqlConnection(SqlServerCommandTimeout.ForWork(connectionString));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        try
        {
            foreach (var batch in batches)
            {
                await using var command = new SqlCommand(batch, connection, transaction);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            // ADR-0004: the ledger rows commit with the script or not at all.
            foreach (var entry in ledgerEntries)
            {
                await LedgerSql.InsertAsync(connection, transaction, entry, cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    // ------------------------------------------------------------------ compare

    private static CompareResult Compare(CompareRequest request, CancellationToken cancellationToken)
    {
        var state = SqlServerDesiredState.From(request.DesiredState);
        using var comparison = KeptComparison.Open(state, request.ConnectionString, request.WithholdColumnDrops, cancellationToken);
        var session = comparison.Session;
        if (session.ModelErrors.Count > 0)
        {
            return new CompareResult(Array.Empty<RawChange>(), session.ModelErrors, UpdateScript: null);
        }

        var result = session.Result!;
        var messages = CollectMessages(result);
        if (messages.Any(m => m.Severity == nameof(DacMessageType.Error)))
        {
            // No changes, and no basis for saying so. Callers fail on the errors
            // rather than treat this as an in-sync database (DiffOperation,
            // ApplyOperation) — an unreadable target never becomes a plan.
            return new CompareResult(Array.Empty<RawChange>(), messages, UpdateScript: null);
        }
        messages.AddRange(comparison.Notes);

        var changes = result.Differences.Select(ToRawChange).ToList();
        var (script, changeScripts) = GenerateUpdateScript(result, request.ConnectionString, changes, messages);
        var validation = ConstraintValidation.Plan(
            state.ModelFiles.SelectMany(f => f.Batches), script, changes, request.ConnectionString, cancellationToken);

        return new CompareResult(validation.Changes(changes), messages, validation.Script(script), validation.ChangeScripts(changeScripts),
            TablesWithColumnChanges(result.Differences),
            ExclusionDependencies: ExclusionDependencies(result),
            WithheldColumnDrops: comparison.Withheld,
            OnlineSteps: validation.Steps)
        {
            RowRules = validation.Rules,
        };
    }

    public Task<IReadOnlyList<RowCheck>> CountRowsAsync(
        string connectionString, IReadOnlyList<RowRule> rules, IApplySession? session = null, CancellationToken cancellationToken = default)
        => RowRules.CountAsync(connectionString, rules, cancellationToken);

    /// <summary>
    /// A comparison that, when asked to, keeps the columns the desired state no longer declares
    /// (<see cref="CompareRequest.WithholdColumnDrops"/>): it compares against the desired state with those
    /// columns put back (<see cref="ColumnKeeper"/>) and reports what it kept. When keeping them is not
    /// possible it is the comparison against the desired state as written, with a note saying why — the
    /// drop is then withheld with the rest of its table's change, which is what the plan reports.
    /// </summary>
    private sealed class KeptComparison : IDisposable
    {
        private readonly ComparisonSession _used;
        private readonly ComparisonSession? _discarded;

        public ComparisonSession Session => _used;
        public IReadOnlyList<WithheldColumnDrop>? Withheld { get; }
        public List<RawMessage> Notes { get; } = new();

        private KeptComparison(ComparisonSession used, ComparisonSession? discarded, IReadOnlyList<WithheldColumnDrop>? withheld)
        {
            _used = used;
            _discarded = discarded;
            Withheld = withheld;
        }

        public static KeptComparison Open(
            SqlServerDesiredState state, string connectionString, bool withholdColumnDrops, CancellationToken cancellationToken)
        {
            // A computed column the engine holds exactly as desired is compared in the engine's own spelling — otherwise
            // its rewritten expression reads as a change on every run (ComputedColumnAligner).
            var batches = ComputedColumnAligner.Align(
                state.ModelFiles.SelectMany(f => f.Batches).ToList(), connectionString, cancellationToken).ToList();
            var first = ComparisonSession.Open(batches, connectionString, cancellationToken);
            if (!withholdColumnDrops || first.ModelErrors.Count > 0 || first.Result is null
                || CollectMessages(first.Result).Any(m => m.Severity == nameof(DacMessageType.Error))
                || ColumnsDropped(first.Result.Differences).Count == 0)
            {
                return new KeptComparison(first, null, null);
            }

            var (kept, why) = ColumnKeeper.TryKeep(batches, connectionString, first.Result, cancellationToken);
            ComparisonSession? second = null;
            if (kept is not null)
            {
                second = ComparisonSession.Open(kept.Batches, connectionString, cancellationToken);
                why = second.ModelErrors.Count > 0
                    ? "the desired state with the column put back does not validate: " + string.Join(" ", second.ModelErrors.Select(e => e.Text))
                    : CollectMessages(second.Result!).FirstOrDefault(m => m.Severity == nameof(DacMessageType.Error))?.Text
                      ?? (ColumnsDropped(second.Result!.Differences).Count > 0
                          ? "the engine still drops a column that was put back"
                          : null);
                if (why is null) return new KeptComparison(second, first, kept.Withheld);
                second.Dispose();
            }

            var note = new RawMessage("Warning", "SCHEMORPH017",
                "A column the desired state no longer declares could not be kept out of the comparison, so the " +
                "change to its table is withheld whole, together with what depends on the table: " + why);
            var fallback = new KeptComparison(first, null, null);
            fallback.Notes.Add(note);
            return fallback;
        }

        public void Dispose()
        {
            _used.Dispose();
            _discarded?.Dispose();
        }
    }

    /// <summary>
    /// Which changes the engine will not leave out unless others are left out with them — the
    /// changes that depend on them while they run. DacFx answers it per difference, and the
    /// answer can name a node inside another object's difference (the foreign key a new table
    /// adds, beneath that table's own difference); a plan names objects, so each is reported as
    /// the object whose difference holds it. Asking excludes nothing — it is a query.
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? ExclusionDependencies(SchemaComparisonResult result)
    {
        var dependents = Dependents(result);
        var dependencies = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var difference in result.Differences)
        {
            var names = dependents(difference);
            if (names.Count > 0) dependencies[FullName(difference)] = names;
        }
        return dependencies.Count == 0 ? null : dependencies;
    }

    /// <summary>
    /// The other changes that depend on a difference, by object name — DacFx's own answer
    /// (<c>GetExcludeDependencies</c>) where it gives one, otherwise the changes whose new
    /// definitions reference it.
    /// </summary>
    /// <remarks>
    /// DacFx builds a node for each dependency it finds, and when the dependent is an object the
    /// comparison did not report — an unchanged view reading the table — that construction throws
    /// (<see cref="NotSupportedException"/> from <c>GetUpdateAction</c>; measured with a table read
    /// by an unchanged view). The question still has an answer the comparison holds: a change
    /// depends on the difference when something in its new definition references that object (a
    /// foreign key added beneath a new table references the table). That is what the engine's own
    /// answer reports where it does answer, but it is a reading of the model, not the engine's
    /// verdict — the apply still checks that verdict after excluding (<see cref="ExcludeAll"/>).
    /// </remarks>
    private static Func<SchemaDifference, IReadOnlyList<string>> Dependents(SchemaComparisonResult result)
    {
        var owner = Owners(result);
        var referencedBy = result.Differences.ToDictionary(FullName, ReferencedFrom, StringComparer.OrdinalIgnoreCase);
        return difference =>
        {
            var name = FullName(difference);
            IEnumerable<string> found;
            try
            {
                found = result.GetExcludeDependencies(difference).Select(owner).ToList();
            }
            catch (Exception e) when (e is NotSupportedException or ArgumentException)
            {
                found = referencedBy.Where(r => r.Value.Contains(name)).Select(r => r.Key);
            }
            return found
                .Where(n => !string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        };
    }

    /// <summary>
    /// The objects a difference's new definition references — anything beneath it included, and a
    /// referenced column counted as its table. Empty for a removal: what is dropped depends on nothing.
    /// </summary>
    private static HashSet<string> ReferencedFrom(SchemaDifference difference)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<SchemaDifference>([difference]);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            foreach (var child in node.Children) stack.Push(child);
            // A changed table's own definition names every key it has kept; only what changed beneath it is new.
            if (node.SourceObject is not { } source
                || (ReferenceEquals(node, difference) && source.ObjectType == Table.TypeClass)) continue;
            foreach (var target in source.GetReferenced(DacQueryScopes.UserDefined))
            {
                referenced.Add(FullName(target));
                if (target.ObjectType == Column.TypeClass && target.Name.Parts.Count > 2)
                    referenced.Add(string.Join(".", target.Name.Parts.Take(2)));
            }
        }
        return referenced;
    }

    /// <summary>
    /// The object a difference node belongs to: itself when it is one of the comparison's own
    /// differences, otherwise the difference it sits beneath. The nodes a dependency query
    /// returns do not lead back up (their <c>Parent</c> is unset), so the tree is walked down
    /// once and each node found under a difference is mapped to it — by name as well as by
    /// identity, since the query may hand back a different instance of the same node.
    /// </summary>
    private static Func<SchemaDifference, string> Owners(SchemaComparisonResult result)
    {
        var byNode = new Dictionary<SchemaDifference, string>(ReferenceEqualityComparer.Instance);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var difference in result.Differences)
        {
            var name = FullName(difference);
            var stack = new Stack<SchemaDifference>(difference.Children);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                byNode.TryAdd(node, name);
                if ((node.SourceObject ?? node.TargetObject) is not null) byName.TryAdd(FullName(node), name);
                foreach (var child in node.Children) stack.Push(child);
            }
        }
        return node =>
            byNode.TryGetValue(node, out var owner) ? owner
            : byName.TryGetValue(FullName(node), out owner) ? owner
            : FullName(node);
    }

    /// <summary>
    /// Generates the deploy script and its per-change attribution for a comparison.
    /// Shared by <see cref="Compare"/> and <see cref="Apply"/> so the CompareResult
    /// the apply gate hashes is byte-identical to the one diff advertised — same
    /// comparison, same generation, hence the same <c>planHash</c>. <paramref name="messages"/>
    /// receives the SCHEMORPH002 warning on failure when the caller collects it
    /// (diff); apply passes null (a failed generation there surfaces at deploy).
    /// </summary>
    private static (string? Script, IReadOnlyList<ChangeScript>? ChangeScripts) GenerateUpdateScript(
        SchemaComparisonResult result, string connectionString, IReadOnlyList<RawChange> changes, List<RawMessage>? messages)
    {
        if (changes.Count == 0)
        {
            return (null, null);
        }

        var databaseName = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        var scriptResult = result.GenerateScript(databaseName);
        if (scriptResult.Success)
        {
            // The attributor reads the script; this one reads the comparison. They
            // are kept apart on purpose — whether rows survive is a fact about the
            // change, not about how the generator chose to word it.
            var dropping = TablesDroppingColumns(result.Differences)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var adding = TablesAddingColumns(result.Differences)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var attributed = UpdateScriptAttributor.Attribute(scriptResult.Script, changes)
                .Select(s => s with
                {
                    DropsColumn = dropping.Contains(s.ObjectName),
                    AddsColumn = adding.Contains(s.ObjectName),
                })
                .ToList();

            return (scriptResult.Script, attributed);
        }

        messages?.Add(new RawMessage("Warning", "SCHEMORPH002",
            $"Update script generation failed: {scriptResult.Message}"));
        return (null, null);
    }

    // ------------------------------------------------------------------ apply

    private static ApplyResult Apply(ApplyRequest request, Func<RawChange, ChangeScript?, ChangeInclusion> includeChange, Action<CompareResult>? onChangesComputed, CancellationToken cancellationToken)
    {
        var state = SqlServerDesiredState.From(request.DesiredState);
        using var comparison = KeptComparison.Open(state, request.ConnectionString, request.WithholdColumnDrops, cancellationToken);
        var session = comparison.Session;
        if (session.ModelErrors.Count > 0)
        {
            return new ApplyResult(false, Array.Empty<RawChange>(), Array.Empty<RawChange>(), session.ModelErrors);
        }

        var result = session.Result!;
        var messages = CollectMessages(result);
        if (messages.Any(m => m.Severity == nameof(DacMessageType.Error)))
        {
            return new ApplyResult(false, Array.Empty<RawChange>(), Array.Empty<RawChange>(), messages);
        }
        messages.AddRange(comparison.Notes);

        // Generate the script and its attribution over the whole comparison —
        // matching diff, which does the same — so the plan the gate recomputes here
        // equals the one diff advertised. The ledger is not a factor: it is created
        // only after this comparison returns (ApplyOperation), so the target compared
        // here is the pristine schema diff saw.
        var compared = result.Differences.Select(ToRawChange).ToList();
        var (script, changeScripts) = GenerateUpdateScript(result, request.ConnectionString, compared, messages: null);
        var validation = ConstraintValidation.Plan(
            state.ModelFiles.SelectMany(f => f.Batches), script, compared, request.ConnectionString, cancellationToken);
        var all = validation.Changes(compared);
        script = validation.Script(script);
        changeScripts = validation.ChangeScripts(changeScripts);
        var tablesWithColumnChanges = TablesWithColumnChanges(result.Differences);

        // Same attribution the hook announces below, so the gate here and the gate
        // the plan was built with judge identical input. This provider reports no
        // column-level data-loss signal yet (see the note on ChangeScript in
        // GenerateUpdateScript), so its classification is unchanged for now —
        // passing the slice is what makes adding one a provider-local change.
        var attributed = (changeScripts ?? Array.Empty<ChangeScript>())
            .ToDictionary(s => s.ObjectName, StringComparer.OrdinalIgnoreCase);
        var dependencies = ExclusionDependencies(result);

        var verdicts = new List<(SchemaDifference Difference, RawChange Change, ChangeInclusion Verdict)>();
        foreach (var difference in result.Differences)
        {
            var change = ToRawChange(difference);
            var verdict = includeChange(change, attributed.GetValueOrDefault(change.ObjectName));
            // A partial verdict is only ever answered for a change whose slice separated its
            // destructive statements, which this provider never reports: DacFx publishes a
            // difference whole. Reaching it here would mean the plan promised a split this
            // apply cannot carry out — refuse rather than run either half silently.
            if (verdict == ChangeInclusion.IncludeWithoutDestructive)
            {
                throw new InvalidOperationException(
                    $"The plan withholds only part of {change.ObjectName}'s change, which the SQL Server provider cannot carry out.");
            }
            verdicts.Add((difference, change, verdict));
        }

        // The same judgment the plan reaches (PlanBuilder.Build): what depends on a withheld
        // change is withheld with it, because the engine will not leave the change out otherwise.
        var withheld = PlanBuilder.Withheld(verdicts.Select(v => (v.Change, v.Verdict)), dependencies);
        var applied = new List<RawChange>();
        var excluded = new List<RawChange>();
        var toExclude = new List<(SchemaDifference Difference, bool MustHold)>();
        foreach (var (difference, change, verdict) in verdicts)
        {
            if (verdict == ChangeInclusion.Include && !withheld.ContainsKey(change.ObjectName))
            {
                applied.Add(change);
            }
            else
            {
                excluded.Add(change);
                // A re-definition runs next either way (strategy 2), so the engine declining to
                // leave it out costs nothing the plan promised — only the rest must hold.
                toExclude.Add((difference, !PlanBuilder.RoutesToRedefine(change)));
            }
        }
        var refusal = ExcludeAll(result, toExclude);
        var publishes = applied.Count > 0;
        applied.AddRange(validation.Unreported);
        // As the plan does (PlanBuilder.Build): what is held out of execution takes its statement with it.
        var heldOut = excluded.Select(c => c.ObjectName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var steps = validation.Steps.Where(s => !heldOut.Contains(s.ObjectName)).ToList();

        onChangesComputed?.Invoke(new CompareResult(all, comparison.Notes, script,
            changeScripts, tablesWithColumnChanges, ExclusionDependencies: dependencies,
            WithheldColumnDrops: comparison.Withheld,
            OnlineSteps: validation.Steps));

        if (!publishes)
        {
            return new ApplyResult(true, applied, excluded, messages) { OnlineSteps = steps };
        }
        if (refusal is not null)
        {
            // Nothing published: what the run would carry out is not what the plan said.
            return new ApplyResult(false, Array.Empty<RawChange>(), excluded, [.. messages, refusal]);
        }

        var publish = result.PublishChangesToDatabase(cancellationToken);
        if (!publish.Success)
        {
            // The publish failed against the engine. DacFx reports it among its own
            // messages — progress lines, "script execution error" framing — and relays the
            // server's error inside SQL72014 ("... Msg 1505, Level 16 ..."). Only that relay
            // is the engine talking, so only it is marked — translated when the server's number
            // is a curated one, marked untranslated otherwise rather than given a guess.
            EngineError? engine = null;
            foreach (var e in publish.Errors)
            {
                var code = $"{e.Prefix}{e.Number}";
                if (e.MessageType == DacMessageType.Error && RelayedServerError(code, e.Message) is { } relayed)
                {
                    engine ??= relayed;
                    messages.Add(new RawMessage(e.MessageType.ToString(), code, relayed.Text));
                    continue;
                }
                messages.Add(new RawMessage(e.MessageType.ToString(), code, e.Message));
            }
            return new ApplyResult(false, applied, excluded, messages) { Engine = engine };
        }

        foreach (var step in validation.OnCreate.Where(s => !heldOut.Contains(s.ObjectName)))
        {
            try
            {
                ExecuteStatement(request.ConnectionString, step.Sql);
            }
            catch (SqlException)
            {
                // The publish has committed, so this is not its failure. The online stage runs the statement again
                // and reports it if it still fails.
                steps.Add(step);
            }
        }

        return new ApplyResult(true, applied, excluded, messages) { OnlineSteps = steps };
    }

    /// <summary>
    /// Leaves every given difference out of the publish, and answers the error that refuses the
    /// publish when one that must hold stays in (<c>SCHEMORPH016</c>) — null when all held.
    /// </summary>
    /// <remarks>
    /// DacFx's <c>Exclude</c> is a request: it declines while an included change depends on the
    /// difference and says so only through its return value, leaving the difference in. Ignoring
    /// that answer is how a change reported excluded could still be published. The dependents are
    /// in the same list (<see cref="PlanBuilder.Withheld"/>), but the engine accepts the requests
    /// only dependents first, so they are repeated until a pass makes no progress. Anything that
    /// must hold and is still included then is a change the plan said would not run — nothing is
    /// published.
    /// </remarks>
    private static RawMessage? ExcludeAll(SchemaComparisonResult result, IReadOnlyList<(SchemaDifference Difference, bool MustHold)> differences)
    {
        var pending = differences.ToList();
        while (pending.Count > 0)
        {
            var declined = pending.Where(d => !result.Exclude(d.Difference)).ToList();
            if (declined.Count == pending.Count) break;
            pending = declined;
        }
        var stillIncluded = pending.Where(d => d.MustHold).Select(d => d.Difference).ToList();
        if (stillIncluded.Count == 0) return null;

        var dependents = Dependents(result);
        var described = stillIncluded.Select(d => dependents(d) is { Count: > 0 } blockers
            ? $"{FullName(d)} (another change depends on it: {string.Join(", ", blockers)})"
            : FullName(d));
        return new RawMessage("Error", "SCHEMORPH016",
            "The engine would carry out a change this plan withholds, so nothing was published: " +
            string.Join("; ", described) + ". The plan could not tell in advance that another change depends on it. " +
            "Enable destructive changes to apply them together, or change the desired state so nothing in this plan depends on the withheld change.");
    }

    // ------------------------------------------------------------------ programmables

    // Resolved on demand, never captured at type-load: the DacFx model type-class
    // statics (Procedure.TypeClass, ...) are only populated once DacFx's model
    // services have initialized (the first TSqlModel build). Baking them into a
    // static field lets an earlier touch of any SqlServerProvider static member
    // freeze them as null, which then NREs every GetObjects for the process.
    private static ModelTypeClass[] ProgrammableTypeClasses =>
    [
        Procedure.TypeClass, View.TypeClass, ScalarFunction.TypeClass,
        TableValuedFunction.TypeClass, DmlTrigger.TypeClass,
    ];

    private static ProgrammableAnalysis AnalyzeProgrammables(SqlServerDesiredState state)
    {
        // Built with per-batch source names so each object knows its defining file.
        // The batch suffix exists because AddOrUpdateObjects REPLACES everything
        // previously registered under the same source name.
        using var model = new TSqlModel(ModelVersion, new TSqlModelOptions());
        foreach (var file in state.ModelFiles)
        {
            var batchIndex = 0;
            foreach (var batch in file.Batches)
            {
                model.AddOrUpdateObjects(NormalizeToCreate(batch), $"{file.Path}::{batchIndex++}", new TSqlObjectOptions());
            }
        }

        var messages = model.Validate()
            .Where(m => m.MessageType == DacMessageType.Error)
            .Select(m => new RawMessage("Error", $"{m.Prefix}{m.Number}", m.Message))
            .ToList();
        if (messages.Count > 0)
        {
            return new ProgrammableAnalysis(Array.Empty<ProgrammableObjectInfo>(), messages);
        }

        var programmables = model.GetObjects(DacQueryScopes.UserDefined, ProgrammableTypeClasses).ToList();
        var names = programmables.Select(FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var textByPath = state.ModelFiles.ToDictionary(f => f.Path, f => f.Text, StringComparer.OrdinalIgnoreCase);

        var objects = new List<ProgrammableObjectInfo>();
        foreach (var obj in programmables)
        {
            var name = FullName(obj);
            var file = SourceFileOf(obj);
            if (file is null)
            {
                messages.Add(new RawMessage("Error", "SCHEMORPH003",
                    $"Programmable object {name} has no source file in the desired state."));
                continue;
            }

            var referenced = obj.GetReferenced(DacQueryScopes.UserDefined).ToList();
            var dependsOn = referenced
                .Select(FullName)
                .Where(r => names.Contains(r) && !r.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // A referenced column names its table in its first two parts; a
            // reference to the table itself (SELECT *) names it directly.
            var dependsOnTables = referenced
                .Where(r => r.ObjectType == Table.TypeClass || r.ObjectType == Column.TypeClass)
                .Select(r => r.ObjectType == Table.TypeClass
                    ? FullName(r)
                    : string.Join(".", r.Name.Parts.Take(2)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var fileText = textByPath[file];
            objects.Add(new ProgrammableObjectInfo(
                name, obj.ObjectType.Name, file, fileText, RewriteToCreateOrAlter(fileText),
                dependsOn, dependsOnTables));
        }

        // ADR-0002: one programmable object per file, with a clear error otherwise —
        // re-applying a shared file per object would redefine its siblings too.
        foreach (var group in objects.GroupBy(o => o.FilePath, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            messages.Add(new RawMessage("Error", "SCHEMORPH004",
                $"One programmable object per file: {group.Key} defines " +
                string.Join(", ", group.Select(o => o.ObjectName).Order(StringComparer.OrdinalIgnoreCase)) + "."));
        }

        return new ProgrammableAnalysis(objects, messages);
    }

    /// <summary>
    /// Idempotent-redefinition rewrite. "CREATE OR ALTER" never matches (OR follows
    /// CREATE), so already-idempotent files pass through unchanged.
    /// </summary>
    private static string RewriteToCreateOrAlter(string sql) =>
        System.Text.RegularExpressions.Regex.Replace(
            sql, @"\bCREATE\s+(PROCEDURE|PROC|FUNCTION|VIEW|TRIGGER)\b",
            "CREATE OR ALTER $1",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));

    /// <summary>
    /// The TSqlModel only accepts plain CREATE syntax; users may still write
    /// CREATE OR ALTER in desired-state files (it is what we execute anyway).
    /// Internal: LiveDefinitionMatcher shares this equivalence.
    /// </summary>
    internal static string NormalizeToCreate(string sql) =>
        System.Text.RegularExpressions.Regex.Replace(
            sql, @"\bCREATE\s+OR\s+ALTER\b", "CREATE",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));

    private static string? SourceFileOf(TSqlObject obj)
    {
        var sourceName = obj.GetSourceInformation()?.SourceName;
        if (sourceName is null) return null;
        var suffix = sourceName.LastIndexOf("::", StringComparison.Ordinal);
        return suffix < 0 ? sourceName : sourceName[..suffix];
    }

    internal static string FullName(TSqlObject obj) => string.Join(".", obj.Name.Parts);

    // ------------------------------------------------------------------ inspect

    private static InspectResult Inspect(InspectRequest request, CancellationToken cancellationToken)
    {
        var dacpacPath = TemporaryWorkspace.NewFile("inspect", ".dacpac");
        try
        {
            var databaseName = new SqlConnectionStringBuilder(request.ConnectionString).InitialCatalog;
            new DacServices(request.ConnectionString).Extract(
                dacpacPath, databaseName, "Schemorph", new Version(0, 0, 1),
                extractOptions: new DacExtractOptions { CommandTimeout = SqlServerCommandTimeout.Seconds(request.ConnectionString) },
                cancellationToken: cancellationToken);

            using var model = new TSqlModel(dacpacPath, DacSchemaModelStorageType.Memory);
            return new InspectResult(RenderDesiredState(model,
                ConstraintValidation.ReadUnchecked(request.ConnectionString, cancellationToken)));
        }
        finally
        {
            // Never speak over the failure being cleaned up after.
            TemporaryWorkspace.TryDelete(dacpacPath);
        }
    }

    // DacFx does not document TSqlModel.GetObjects' enumeration order as stable
    // (unlike the Postgres provider, whose catalog queries carry an explicit
    // ORDER BY). Every GetObjects() call below is sorted by full object name so
    // the rendered desired state is reproducible across runs and independent of
    // however the objects were added to the model — see
    // SqlServerDesiredStateDeterminismTests.
    internal static IReadOnlyList<DesiredStateFile> RenderDesiredState(
        TSqlModel model, IReadOnlyList<ConstraintValidation.Constraint>? uncheckedConstraints = null)
    {
        // The model does not say which constraints the database never checked against its rows; without the clause the
        // files would ask for a check the database they describe has not made.
        var unchecked_ = (uncheckedConstraints ?? []).Where(c => c.Name is not null)
            .Select(c => $"{c.Schema}.{c.Name}").ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Conventional layout (architecture.md): one file per object, grouped by kind.
        var kinds = new (ModelTypeClass Type, string Directory)[]
        {
            (Table.TypeClass, "tables"),
            (View.TypeClass, "views"),
            (Procedure.TypeClass, "procedures"),
            (ScalarFunction.TypeClass, "functions"),
            (TableValuedFunction.TypeClass, "functions"),
            (DmlTrigger.TypeClass, "triggers"),
        };

        // Constraints and indexes are separate top-level elements in the DacFx
        // model even when declared inline; fold them into their table's file so
        // each file is a complete, self-applicable desired state.
        var attachments = new Dictionary<string, List<(string Name, string Script)>>(StringComparer.OrdinalIgnoreCase);
        var attachmentTypes = new[]
        {
            PrimaryKeyConstraint.TypeClass, ForeignKeyConstraint.TypeClass,
            UniqueConstraint.TypeClass, CheckConstraint.TypeClass,
            DefaultConstraint.TypeClass, Index.TypeClass,
        };
        foreach (var obj in model.GetObjects(DacQueryScopes.UserDefined, attachmentTypes)
                     .OrderBy(FullName, StringComparer.Ordinal))
        {
            if (!obj.TryGetScript(out var script)) continue;
            var table = obj.GetReferenced(DacQueryScopes.UserDefined)
                .FirstOrDefault(r => r.ObjectType == Table.TypeClass);
            if (table is null) continue;
            var key = string.Join(".", table.Name.Parts);
            if (unchecked_.Contains(FullName(obj)))
                script = ConstraintValidation.WithNoCheck(script);
            (attachments.TryGetValue(key, out var list) ? list : attachments[key] = new())
                .Add((FullName(obj), script));
        }

        var rendered = new List<DesiredStateFile>();
        foreach (var (type, directory) in kinds)
        {
            foreach (var obj in model.GetObjects(DacQueryScopes.UserDefined, type)
                         .OrderBy(FullName, StringComparer.Ordinal))
            {
                if (!obj.TryGetScript(out var script)) continue;

                var fullName = string.Join(".", obj.Name.Parts);
                if (Schemorph.Core.Ledger.LedgerObjects.IsLedgerObject(fullName)) continue;   // self-exclusion
                var content = new StringBuilder().AppendLine(script.Trim()).AppendLine("GO");
                if (type == Table.TypeClass && attachments.TryGetValue(fullName, out var extras))
                {
                    // Already sorted by name — attachments were appended in the same
                    // FullName-ordered pass that built this dictionary, above.
                    foreach (var (_, extraScript) in extras)
                    {
                        content.AppendLine(extraScript.Trim()).AppendLine("GO");
                    }
                }

                rendered.Add(new DesiredStateFile(
                    $"{directory}/{DesiredStateFile.SafeSegment(fullName)}.sql", content.ToString()));
            }
        }

        return rendered;
    }

    // ------------------------------------------------------------------ shared

    /// <summary>
    /// Security principals (users, logins, roles, role membership, permissions)
    /// are excluded from the SQL Server declarative diff — the open per-provider
    /// edge-case classification of design principle §2, settled here (ADR-0006).
    /// They are not the structural state the declarative strategy owns; a code-gen
    /// desired-state never emits them; and dropping a login because it is "absent
    /// from the desired state" is exactly the silent destruction §4 forbids
    /// (DacFx reported <c>DROP USER [app-login]</c> as a non-destructive change,
    /// slipping past the destructive gate). Managing principals declaratively is a
    /// future opt-in, added when a consumer actually needs it — not a default.
    /// </summary>
    private static readonly ObjectType[] ExcludedSecurityPrincipalTypes =
    {
        ObjectType.Users, ObjectType.Logins, ObjectType.LinkedServerLogins,
        ObjectType.DatabaseRoles, ObjectType.ApplicationRoles, ObjectType.ServerRoles,
        ObjectType.RoleMembership, ObjectType.ServerRoleMembership, ObjectType.Permissions,
    };

    /// <summary>
    /// The comparison policy shared by compare and apply. Reports the full
    /// structural delta (inclusion policy is injected by the core) minus the
    /// object classes Schemorph deliberately does not manage declaratively.
    /// </summary>
    internal static void ConfigureCompareOptions(DacDeployOptions options)
    {
        options.BlockOnPossibleDataLoss = false;
        options.DropObjectsNotInSource = true;
        // ADR-0004: a mid-stream publish failure must leave the schema untouched.
        options.IncludeTransactionalScripts = true;
        // DacFx validates the constraints a publish adds after the publish has committed, in statements the
        // plan cannot see and a failure of which no later comparison finds. ConstraintValidation plans them.
        options.ScriptNewConstraintValidation = false;
        // Column order is not meaningful state for a declarative SQL-first model:
        // a code-generated CREATE TABLE lists columns in logical order, which
        // rarely matches a live table's physical ordinal after columns were added
        // over time. Honoring the difference makes DacFx rebuild the whole table
        // (new table, copy rows, drop, rename) just to re-seat a column — turning
        // an additive `ALTER TABLE ADD` into full data motion on every unrelated
        // table. Ignoring it keeps additive changes in place (§4: don't rebuild a
        // data-holding table for a cosmetic reorder).
        options.IgnoreColumnOrder = true;
        // Security principals are out of the declarative model by default (ADR-0006).
        options.ExcludeObjectTypes = (options.ExcludeObjectTypes ?? Array.Empty<ObjectType>())
            .Concat(ExcludedSecurityPrincipalTypes)
            .Distinct()
            .ToArray();
    }

    /// <summary>Model build + dacpac + SchemaComparison lifecycle for compare/apply.</summary>
    private sealed class ComparisonSession : IDisposable
    {
        public List<RawMessage> ModelErrors { get; private init; } = new();
        public SchemaComparisonResult? Result { get; private init; }
        private string? _dacpacPath;

        public static ComparisonSession Open(IEnumerable<string> batches, string connectionString, CancellationToken cancellationToken)
        {
            using var model = new TSqlModel(ModelVersion, new TSqlModelOptions());
            foreach (var batch in batches)
            {
                model.AddObjects(NormalizeToCreate(batch));
            }

            var errors = model.Validate()
                .Where(m => m.MessageType == DacMessageType.Error)
                .Select(m => new RawMessage("Error", $"{m.Prefix}{m.Number}", m.Message))
                .ToList();
            if (errors.Count > 0)
            {
                return new ComparisonSession { ModelErrors = errors };
            }

            var dacpacPath = TemporaryWorkspace.NewFile("compare", ".dacpac");
            DacPackageExtensions.BuildPackage(dacpacPath, model,
                new PackageMetadata { Name = "SchemorphDesiredState", Version = "0.0.1" });

            var comparison = new SchemaComparison(
                new SchemaCompareDacpacEndpoint(dacpacPath),
                new SchemaCompareDatabaseEndpoint(connectionString));

            ConfigureCompareOptions(comparison.Options);

            return new ComparisonSession
            {
                Result = comparison.Compare(cancellationToken),
                _dacpacPath = dacpacPath,
            };
        }

        public void Dispose()
        {
            if (_dacpacPath is not null) TemporaryWorkspace.TryDelete(_dacpacPath);
        }
    }

    private static List<RawMessage> CollectMessages(SchemaComparisonResult result)
    {
        var messages = result.GetErrors()
            .Select(e => new RawMessage(e.MessageType.ToString(), $"{e.Prefix}{e.Number}", e.Message))
            .ToList();
        if (RestrictedComparisonWarning(messages) is { } restricted)
        {
            messages.Add(restricted);
        }
        return messages;
    }

    /// <summary>
    /// An incomplete comparison must never read as an in-sync database: when the
    /// target could not be read in full, changes to what was missed are simply
    /// absent, so "no differences" means nothing. This surfaces that as an
    /// explicit warning.
    ///
    /// Keyed on the *effect* — a comparison that reported an error — rather than
    /// on any particular missing permission, because measurement
    /// showed permissions do not predict completeness in either direction:
    ///
    ///   login                                  server VAD / db VD / obj VD   changes
    ///   db_owner, no server-scope grant                 0 / 1 / 1            complete
    ///   db_datareader + DENY VIEW DEFINITION            0 / 0 / 0            EMPTY
    ///   db-scope GRANT + object-level DENY              0 / 1 / 0            EMPTY
    ///
    /// The first row is the shape this tool's own docs recommend, and it reads
    /// everything — so firing on "lacks VIEW ANY DEFINITION" is a false positive
    /// on the common least-privilege setup. The third row is why checking the
    /// database-scoped permission instead would be worse: it looks granted while
    /// the comparison still comes back empty, trading a false positive for a
    /// false negative in a safety warning.
    ///
    /// What does separate them is that DacFx reports an error ("the reverse
    /// engineering operation cannot continue…") in exactly the incomplete cases,
    /// while the complete one carries only the benign server-scope warning. Note
    /// that warning is doubly inapplicable here: it restricts the comparison "to
    /// database scoped elements if the source is a database", and this provider's
    /// source is always a dacpac.
    ///
    /// Source-model errors never reach this point — <see cref="ComparisonSession.Open"/>
    /// returns them separately — so an error here is about reading the target.
    /// </summary>
    internal static RawMessage? RestrictedComparisonWarning(IReadOnlyList<RawMessage> messages)
    {
        var errors = messages.Where(m => m.Severity == "Error").ToList();
        if (errors.Count == 0) return null;

        // Echo what the engine actually said instead of asserting a cause: the
        // reason ("no permission on the database" vs "denied on at least one
        // object") decides what the operator has to fix.
        var reported = string.Join(" ", errors.Select(e => e.Text));
        return new RawMessage("Warning", "SCHEMORPH008",
            "The comparison could not read the target completely, so changes to what it missed are absent " +
            "from this plan — a partial or empty result must not be read as \"in sync\". Reported: " + reported);
    }

    /// <summary>
    /// Tables where an existing column's definition changes. DacFx reports this
    /// as a Change difference on the table with a Change difference on the column
    /// beneath it — the shape a retype, a nullability flip or a collation change
    /// all take. Column additions and removals are deliberately not included:
    /// they leave an explicitly-projected dependent object's meaning intact, and
    /// treating every additive column as an invalidation would redefine the world
    /// on the most common change there is.
    /// </summary>
    private static IReadOnlyList<string> TablesWithColumnChanges(IEnumerable<SchemaDifference> differences) =>
        differences
            .Where(d => d.UpdateAction == SchemaUpdateAction.Change
                        && (d.SourceObject ?? d.TargetObject)?.ObjectType == Table.TypeClass
                        && d.Children.Any(c => c.UpdateAction == SchemaUpdateAction.Change
                                               && (c.SourceObject ?? c.TargetObject)?.ObjectType == Column.TypeClass))
            .Select(FullName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Tables that lose a column the desired state no longer declares — the
    /// signal the destructive gate reads. Judged on the comparison tree rather
    /// than the emitted script, so the distinction is proven rather than
    /// pattern-matched: DacFx reports the removal as a Delete difference on the
    /// column beneath a Change on its table.
    ///
    /// A column that is dropped and re-added under the same name is deliberately
    /// excluded, matching the criterion itself: its new values are the new
    /// definition's output, so they are replaced rather than lost, and
    /// <c>SCHEMORPH107</c> already describes that shape. The line is
    /// recoverability, which is why the name — not the pair of actions — decides.
    /// </summary>
    private static IReadOnlyList<string> TablesDroppingColumns(IEnumerable<SchemaDifference> differences) =>
        differences
            .Where(d => d.UpdateAction == SchemaUpdateAction.Change
                        && (d.SourceObject ?? d.TargetObject)?.ObjectType == Table.TypeClass
                        && DropsAColumn(d.Children))
            .Select(FullName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Tables that gain a column the live table does not have: an added column that is not the
    /// re-creation of a dropped one of the same name. Beside a column the desired state no longer
    /// declares, that is the shape a column rename takes (<c>SCHEMORPH012</c>).
    /// </summary>
    private static IReadOnlyList<string> TablesAddingColumns(IEnumerable<SchemaDifference> differences) =>
        differences
            .Where(d => d.UpdateAction == SchemaUpdateAction.Change
                        && (d.SourceObject ?? d.TargetObject)?.ObjectType == Table.TypeClass)
            .Where(d =>
            {
                var columns = d.Children
                    .Where(c => (c.SourceObject ?? c.TargetObject)?.ObjectType == Column.TypeClass)
                    .ToList();
                var deleted = columns.Where(c => c.UpdateAction == SchemaUpdateAction.Delete)
                    .Select(ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return columns.Any(c => c.UpdateAction == SchemaUpdateAction.Add && !deleted.Contains(ColumnName(c)));
            })
            .Select(FullName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>A table's columns that the comparison drops without putting back (see <see cref="TablesDroppingColumns"/>).</summary>
    internal sealed record DroppedColumns(string Schema, string Table, IReadOnlyList<string> Columns);

    /// <summary>
    /// The columns each table loses, by the table's name — what a comparison asked to keep them
    /// (<see cref="KeptComparison"/>) has to put back. A column dropped and re-added under the same name is
    /// not among them, as in <see cref="TablesDroppingColumns"/>.
    /// </summary>
    internal static IReadOnlyDictionary<string, DroppedColumns> ColumnsDropped(IEnumerable<SchemaDifference> differences)
    {
        var dropped = new Dictionary<string, DroppedColumns>(StringComparer.OrdinalIgnoreCase);
        foreach (var difference in differences)
        {
            if (difference.UpdateAction != SchemaUpdateAction.Change
                || (difference.SourceObject ?? difference.TargetObject) is not { } table
                || table.ObjectType != Table.TypeClass
                || table.Name.Parts.Count < 2) continue;

            var columns = difference.Children
                .Where(c => (c.SourceObject ?? c.TargetObject)?.ObjectType == Column.TypeClass)
                .ToList();
            var readded = columns.Where(c => c.UpdateAction == SchemaUpdateAction.Add)
                .Select(ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var lost = columns.Where(c => c.UpdateAction == SchemaUpdateAction.Delete && !readded.Contains(ColumnName(c)))
                .Select(ColumnName).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.Ordinal).ToList();
            if (lost.Count > 0)
                dropped[FullName(difference)] = new DroppedColumns(table.Name.Parts[0], table.Name.Parts[1], lost);
        }
        return dropped;
    }

    private static bool DropsAColumn(IEnumerable<SchemaDifference> children)
    {
        var columns = children
            .Where(c => (c.SourceObject ?? c.TargetObject)?.ObjectType == Column.TypeClass)
            .ToList();

        var readded = columns
            .Where(c => c.UpdateAction == SchemaUpdateAction.Add)
            .Select(ColumnName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return columns.Any(c => c.UpdateAction == SchemaUpdateAction.Delete
                                && !readded.Contains(ColumnName(c)));
    }

    private static string ColumnName(SchemaDifference difference) =>
        (difference.SourceObject ?? difference.TargetObject)?.Name.Parts is { Count: > 0 } parts
            ? parts[^1]
            : difference.Name ?? string.Empty;

    private static RawChange ToRawChange(SchemaDifference difference) => new(
        difference.UpdateAction.ToString(),
        (difference.SourceObject ?? difference.TargetObject)?.ObjectType.Name ?? "Unknown",
        FullName(difference));

    private static string FullName(SchemaDifference difference)
    {
        var parts = (difference.SourceObject ?? difference.TargetObject)?.Name.Parts;
        return parts is { Count: > 0 } ? string.Join(".", parts) : difference.Name ?? "(unnamed)";
    }
}
