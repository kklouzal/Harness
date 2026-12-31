internal abstract class CoalescingWakeSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);
    private volatile bool _watched;

    /// <summary>True while <see cref="BackgroundWorkWatch"/> looks for this worker's work every second and signals it.</summary>
    internal bool Watched { set => _watched = value; }

    /// <summary>How long a worker with nothing to do waits for a signal: its own poll, or the slow one while it is watched.</summary>
    internal TimeSpan Idle(TimeSpan poll) => _watched ? BackgroundWorkWatch.FallbackInterval : poll;

    internal void Signal()
    {
        // Already pending: the common case for frequent producers, without the exception Release would throw.
        if (_pending.CurrentCount != 0) return;
        try
        {
            _pending.Release();
        }
        catch (SemaphoreFullException)
        {
            // One pending wakeup is enough; durable state remains authoritative.
        }
    }

    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _pending.WaitAsync(timeout, cancellationToken);

    // As above, with the timeout measured on time's clock. Returns whether a signal ended the wait.
    internal async Task<bool> WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        if (ReferenceEquals(time, TimeProvider.System)) return await WaitAsync(timeout, cancellationToken);
        using var deadline = new CancellationTokenSource(timeout, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await _pending.WaitAsync(wait.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    // After a pass that found no work: until a signal, at most timeout. A signal is served no sooner than spacing after
    // the wait began, so frequent signals cost no more passes than polling every spacing did, and no signal waits longer.
    internal async Task WaitIdleAsync(TimeSpan timeout, TimeSpan spacing, TimeProvider time, CancellationToken cancellationToken)
    {
        var idleSince = time.GetTimestamp();
        if (!await WaitAsync(timeout, time, cancellationToken)) return;
        var remaining = spacing - time.GetElapsedTime(idleSince);
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining, time, cancellationToken);
    }

    public void Dispose() => _pending.Dispose();
}
