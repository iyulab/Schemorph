using Schemorph.Core.Ledger;
using Schemorph.Core.Operations;
using Schemorph.Core.Providers;

namespace Schemorph.Core.Tests.Operations;

/// <summary>One apply at a time: what the core does under the provider's lock, and without it.</summary>
public sealed class ApplyLockTests
{
    private sealed class WatchedLedger(FakeLedger inner, Func<bool> locked) : ILedgerStore
    {
        public List<bool> LockedAt { get; } = [];

        private T Seen<T>(T result) { LockedAt.Add(locked()); return result; }

        public Task EnsureInitializedAsync(string connectionString, IApplySession? session = null, CancellationToken ct = default)
            => Seen(inner.EnsureInitializedAsync(connectionString, session, ct));

        public Task<string?> FindObstacleAsync(string connectionString, CancellationToken ct = default)
            => Seen(inner.FindObstacleAsync(connectionString, ct));

        public Task AppendAsync(string connectionString, IReadOnlyList<LedgerEntry> entries, IApplySession? session = null, CancellationToken ct = default)
            => Seen(inner.AppendAsync(connectionString, entries, session, ct));

        public Task<IReadOnlyList<LedgerEntry>> ReadAsync(string connectionString, string kind, CancellationToken ct = default)
            => Seen(inner.ReadAsync(connectionString, kind, ct));
    }

    private static FakeProvider Provider(ApplyAtomicity atomicity = ApplyAtomicity.Partial, bool succeeds = true) => new()
    {
        Capabilities = new ProviderCapabilities(["fake"], atomicity),
        DesiredState = new FakeDesiredState(),
        Programmables = new ProgrammableAnalysis([], []),
        ApplyOutcome = new ApplyResult(succeeds, [], [], []),
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_history_is_read_and_written_under_the_lock_and_the_lock_ends_with_the_apply(bool succeeds)
    {
        var provider = Provider(succeeds: succeeds);
        var ledger = new WatchedLedger(new FakeLedger(), () => provider.LockHeld);

        var outcome = await ApplyOperation.RunAsync(provider, ledger, new ApplyOperation.Request("schema", "conn"));

        Assert.Equal(succeeds, outcome.Success);
        Assert.NotEmpty(ledger.LockedAt);
        Assert.DoesNotContain(false, ledger.LockedAt);
        Assert.False(provider.LockHeld);
    }

    [Fact]
    public async Task An_apply_waits_for_the_one_that_is_running_and_says_so_once()
    {
        var provider = Provider();
        provider.LockedByAnother = true;
        var waiting = new TaskCompletionSource();
        var announced = 0;

        var apply = ApplyOperation.RunAsync(provider, new FakeLedger(), new ApplyOperation.Request("schema", "conn"),
            onWaiting: () => { announced++; waiting.TrySetResult(); });
        await waiting.Task;
        Assert.Empty(provider.ApplyRequests);
        provider.LockedByAnother = false;

        Assert.True((await apply).Success);
        Assert.Equal(1, announced);
    }

    [Fact]
    public async Task An_apply_that_waited_long_enough_reports_the_other_one_and_does_nothing()
    {
        var provider = Provider(ApplyAtomicity.Transactional);
        provider.LockedByAnother = true;

        var outcome = await ApplyOperation.RunAsync(provider, new FakeLedger(),
            new ApplyOperation.Request("schema", "conn", LockTimeout: TimeSpan.FromMilliseconds(20)));

        Assert.False(outcome.Success);
        Assert.Equal(ApplyOperation.FailureStage.InProgress, outcome.Stage);
        Assert.Equal("apply_in_progress", Assert.Single(outcome.Errors).Code);
        Assert.Empty(provider.ApplyRequests);
        Assert.Empty(provider.SessionOptionsSeen);
    }
}
