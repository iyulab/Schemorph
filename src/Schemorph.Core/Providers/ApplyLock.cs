namespace Schemorph.Core.Providers;

/// <summary>
/// The wait for the lock that lets one apply at a time work on a target
/// (<see cref="IDatabaseProvider.AcquireApplyLockAsync"/>). The provider asks its engine for the lock without
/// waiting, and the waiting happens here: a request that waits inside the engine holds a snapshot while it does,
/// and on PostgreSQL the concurrent index build of the apply that has the lock waits for exactly such snapshots -
/// the two would wait for each other.
/// </summary>
public static class ApplyLock
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    /// <param name="tryAcquire">Asks for the lock once and returns at once: true when it was granted.</param>
    /// <param name="timeout">How long to keep asking; null asks until it is granted.</param>
    /// <param name="onWaiting">Fires once, when the first request was not granted.</param>
    /// <exception cref="ApplyInProgressException">The lock was not granted within <paramref name="timeout"/>.</exception>
    public static async Task WaitAsync(
        Func<CancellationToken, Task<bool>> tryAcquire, TimeSpan? timeout, Action? onWaiting, CancellationToken cancellationToken)
    {
        var started = TimeProvider.System.GetTimestamp();
        var announced = false;
        while (!await tryAcquire(cancellationToken))
        {
            if (!announced)
            {
                announced = true;
                onWaiting?.Invoke();
            }
            if (timeout is { } limit && TimeProvider.System.GetElapsedTime(started) >= limit)
            {
                throw new ApplyInProgressException(limit);
            }
            await Task.Delay(Interval, cancellationToken);
        }
    }
}

/// <summary>Another apply held the target for longer than this one was allowed to wait. Nothing was read or changed.</summary>
public sealed class ApplyInProgressException(TimeSpan waited)
    : Exception($"Another apply is working on this database and did not finish within {waited.TotalSeconds:0.###} s. Nothing was applied.");
