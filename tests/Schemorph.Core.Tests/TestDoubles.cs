using Schemorph.Core.Ledger;
using Schemorph.Core.Providers;

namespace Schemorph.Core.Tests;

/// <summary>Records executed scripts; every other provider capability is out of scope for core tests.</summary>
internal sealed class FakeProvider : IDatabaseProvider
{
    public List<string> ExecutedScripts { get; } = new();
    public List<(string Script, IReadOnlyList<LedgerEntry> Entries)> AtomicExecutions { get; } = new();

    /// <summary>Entries passed to the atomic overload land here, mirroring the real
    /// same-transaction commit (they become visible to subsequent reads).</summary>
    public FakeLedger? Ledger { get; init; }

    /// <summary>Scripts containing this marker throw, simulating a failing statement.</summary>
    public string? FailOnScriptContaining { get; init; }

    /// <summary>What <see cref="DescribeEngineError"/> answers (default: nothing is an engine error).</summary>
    public Func<Exception, EngineError?>? EngineErrorDescriber { get; init; }

    public EngineError? DescribeEngineError(Exception exception) => EngineErrorDescriber?.Invoke(exception);

    public string Name => "fake";

    /// <summary>Overridable so operation tests can exercise the declared atomicity flowing into plans.</summary>
    public ProviderCapabilities Capabilities { get; init; } =
        new(new[] { "fake" }, ApplyAtomicity.Partial);

    /// <summary>Returned by <see cref="BeginApplySessionAsync"/> — null (Partial, the default) unless a test sets one.</summary>
    public IApplySession? Session { get; init; }

    /// <summary>Every session value a call was made with, in call order — asserts session threading.</summary>
    public List<IApplySession?> SessionsSeen { get; } = new();

    /// <summary>The options each <see cref="BeginApplySessionAsync"/> call was made with, in call order.</summary>
    public List<ApplySessionOptions?> SessionOptionsSeen { get; } = new();

    public Task<IApplySession?> BeginApplySessionAsync(string connectionString, ApplySessionOptions? options = null, CancellationToken ct = default)
    {
        SessionOptionsSeen.Add(options);
        return Task.FromResult(Session);
    }

    /// <summary>Another apply holds the target for as long as this is true.</summary>
    public bool LockedByAnother { get; set; }

    /// <summary>Whether this provider's lock is held right now, for tests that check what runs under it.</summary>
    public bool LockHeld { get; private set; }

    public async Task<IAsyncDisposable> AcquireApplyLockAsync(
        string connectionString, TimeSpan? timeout = null, Action? onWaiting = null, CancellationToken ct = default)
    {
        await ApplyLock.WaitAsync(_ => Task.FromResult(!LockedByAnother), timeout, onWaiting, ct);
        LockHeld = true;
        return new Release(this);
    }

    private sealed class Release(FakeProvider owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            owner.LockHeld = false;
            return ValueTask.CompletedTask;
        }
    }

    public Task ExecuteScriptAsync(string connectionString, string script, IApplySession? session = null, CancellationToken ct = default)
        => ExecuteScriptAsync(connectionString, script, Array.Empty<LedgerEntry>(), session, ct);

    public Task ExecuteScriptAsync(string connectionString, string script, IReadOnlyList<LedgerEntry> ledgerEntries, IApplySession? session = null, CancellationToken ct = default)
    {
        SessionsSeen.Add(session);
        if (FailOnScriptContaining is not null && script.Contains(FailOnScriptContaining))
        {
            throw new InvalidOperationException($"boom: {script}");
        }
        ExecutedScripts.Add(script);
        AtomicExecutions.Add((script, ledgerEntries));
        Ledger?.Entries.AddRange(ledgerEntries);
        return Task.CompletedTask;
    }

    /// <summary>The objects <see cref="RedefineAsync"/> was asked to re-define, in order.</summary>
    public List<ProgrammableObjectInfo> Redefined { get; } = new();

    public Task RedefineAsync(string connectionString, ProgrammableObjectInfo obj, IReadOnlyList<LedgerEntry> ledgerEntries, IApplySession? session = null, CancellationToken ct = default)
    {
        Redefined.Add(obj);
        return ExecuteScriptAsync(connectionString, obj.ApplyScript, ledgerEntries, session, ct);
    }

    /// <summary>Lint signals returned for every script (default: none).</summary>
    public List<MigrationLintSignal> LintSignals { get; } = new();

    public Task<IReadOnlyList<MigrationLintSignal>> LintMigrationScriptAsync(string scriptText, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<MigrationLintSignal>>(LintSignals);

    public Task<InspectResult> InspectAsync(InspectRequest request, CancellationToken ct = default)
        => throw new NotSupportedException();

    // The three below are seeded only by tests that drive a whole operation
    // (ApplyOperation); left unseeded they keep the narrower contract the
    // strategy-level tests rely on — an unexpected call is a test bug, not a
    // silent empty result.

    /// <summary>Returned by <see cref="LoadDesiredStateAsync"/> when set.</summary>
    public IDesiredState? DesiredState { get; init; }

    /// <summary>Returned by <see cref="AnalyzeProgrammablesAsync"/> when set.</summary>
    public ProgrammableAnalysis? Programmables { get; init; }

    /// <summary>Returned by <see cref="ApplyAsync"/> when set, after announcing <see cref="Computed"/>.</summary>
    public ApplyResult? ApplyOutcome { get; init; }

    /// <summary>The comparison <see cref="ApplyAsync"/> announces through its hook.</summary>
    public CompareResult? Computed { get; init; }

    public Task<IDesiredState> LoadDesiredStateAsync(string desiredStateDirectory, CancellationToken ct = default)
        => DesiredState is null ? throw new NotSupportedException() : Task.FromResult(DesiredState);

    /// <summary>Returned by <see cref="CompareAsync"/> when set.</summary>
    public CompareResult? CompareOutcome { get; init; }

    /// <summary>Every request a compare was made with, in call order.</summary>
    public List<CompareRequest> CompareRequests { get; } = new();

    /// <summary>Every request an apply was made with, in call order.</summary>
    public List<ApplyRequest> ApplyRequests { get; } = new();

    public Task<CompareResult> CompareAsync(CompareRequest request, CancellationToken ct = default)
    {
        CompareRequests.Add(request);
        return CompareOutcome is null ? throw new NotSupportedException() : Task.FromResult(CompareOutcome);
    }

    public Task<ApplyResult> ApplyAsync(ApplyRequest request, Func<RawChange, ChangeScript?, ChangeInclusion> include, Action<CompareResult>? onChangesComputed = null, IApplySession? session = null, CancellationToken ct = default)
    {
        SessionsSeen.Add(session);
        ApplyRequests.Add(request);
        if (ApplyOutcome is null) throw new NotSupportedException();
        if (Computed is not null) onChangesComputed?.Invoke(Computed);
        return Task.FromResult(ApplyOutcome);
    }

    public Task<ProgrammableAnalysis> AnalyzeProgrammablesAsync(IDesiredState desiredState, CancellationToken ct = default)
        => Programmables is null ? throw new NotSupportedException() : Task.FromResult(Programmables);

    /// <summary>Object names whose live definition "matches" the file (brownfield reconciliation).</summary>
    public HashSet<string> MatchingLiveObjects { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every object set the runner asked to match, for asserting when live lookups happen.</summary>
    public List<IReadOnlyList<string>> LiveMatchQueries { get; } = new();

    public Task<IReadOnlyList<ProgrammableObjectInfo>> FilterMatchingLiveDefinitionsAsync(
        string connectionString, IReadOnlyList<ProgrammableObjectInfo> objects, CancellationToken ct = default, IApplySession? session = null)
    {
        LiveMatchQueries.Add(objects.Select(o => o.ObjectName).ToList());
        return Task.FromResult<IReadOnlyList<ProgrammableObjectInfo>>(
            objects.Where(o => MatchingLiveObjects.Contains(o.ObjectName)).ToList());
    }

    /// <summary>Object names absent from the live database; everything else is taken to exist.</summary>
    public HashSet<string> MissingLiveObjects { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every object set the runner asked about existence, for asserting when that lookup happens.</summary>
    public List<IReadOnlyList<string>> LiveExistenceQueries { get; } = new();

    public Task<IReadOnlyList<ProgrammableObjectInfo>> FilterExistingLiveAsync(
        string connectionString, IReadOnlyList<ProgrammableObjectInfo> objects, CancellationToken ct = default, IApplySession? session = null)
    {
        LiveExistenceQueries.Add(objects.Select(o => o.ObjectName).ToList());
        return Task.FromResult<IReadOnlyList<ProgrammableObjectInfo>>(
            objects.Where(o => !MissingLiveObjects.Contains(o.ObjectName)).ToList());
    }
}

/// <summary>A loaded desired state with nothing to complain about (or the warnings/errors given).</summary>
internal sealed record FakeDesiredState(
    IReadOnlyList<RawMessage>? WarningList = null,
    IReadOnlyList<RawMessage>? ErrorList = null) : IDesiredState
{
    public IReadOnlyList<RawMessage> Warnings => WarningList ?? Array.Empty<RawMessage>();
    public IReadOnlyList<RawMessage> Errors => ErrorList ?? Array.Empty<RawMessage>();
}

/// <summary>In-memory ledger; entry order stands in for the persisted insertion order.</summary>
internal sealed class FakeLedger : ILedgerStore
{
    public List<LedgerEntry> Entries { get; } = new();

    /// <summary>Simulates a ledger that cannot be written to (e.g. connection loss).</summary>
    public bool AppendThrows { get; set; }

    /// <summary>Simulates a login that may not create the ledger table.</summary>
    public bool InitializeThrows { get; set; }

    /// <summary>Why the history cannot be written, as the store finds out before an apply.</summary>
    public string? Obstacle { get; set; }

    public Task<string?> FindObstacleAsync(string connectionString, CancellationToken ct = default) => Task.FromResult(Obstacle);

    public List<IApplySession?> EnsureInitializedSessionsSeen { get; } = new();
    public List<IApplySession?> AppendSessionsSeen { get; } = new();

    public Task EnsureInitializedAsync(string connectionString, IApplySession? session = null, CancellationToken ct = default)
    {
        EnsureInitializedSessionsSeen.Add(session);
        if (InitializeThrows) throw new InvalidOperationException("CREATE TABLE permission denied");
        return Task.CompletedTask;
    }

    public Task AppendAsync(string connectionString, IReadOnlyList<LedgerEntry> entries, IApplySession? session = null, CancellationToken ct = default)
    {
        AppendSessionsSeen.Add(session);
        if (AppendThrows) throw new InvalidOperationException("ledger unavailable");
        Entries.AddRange(entries);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<LedgerEntry>> ReadAsync(string connectionString, string kind, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<LedgerEntry>>(Entries.Where(e => e.Kind == kind).ToList());
}

/// <summary>A session whose commit/rollback/dispose calls are observable, for Core-level tests that never touch a real database.</summary>
internal sealed class FakeApplySession : IApplySession
{
    public bool Committed { get; private set; }
    public bool RolledBack { get; private set; }
    public bool Disposed { get; private set; }

    /// <summary>Simulates a commit that throws (e.g. the connection drops between the last statement and the acknowledgement).</summary>
    public bool CommitThrows { get; set; }

    /// <summary>Simulates a rollback that throws (the same broken connection that failed the stage).</summary>
    public bool RollbackThrows { get; set; }

    public Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (CommitThrows) throw new InvalidOperationException("commit failed: connection lost");
        Committed = true;
        return Task.CompletedTask;
    }

    public Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (RollbackThrows) throw new InvalidOperationException("rollback failed: connection lost");
        RolledBack = true;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
