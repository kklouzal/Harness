using System.Collections.Concurrent;

internal sealed class ExecJobWakeSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<long, TaskCompletionSource>>
        _completionWaiters = new();
    private long _nextWaiterId;

    internal void Signal()
    {
        try { _pending.Release(); }
        catch (SemaphoreFullException) { }
    }

    internal Task<bool> WaitAsync(TimeSpan interval, CancellationToken token) =>
        _pending.WaitAsync(interval, token);

    internal CompletionRegistration RegisterCompletion(Guid jobId)
    {
        var waiterId = Interlocked.Increment(ref _nextWaiterId);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiters = _completionWaiters.GetOrAdd(jobId, static _ => new());
        waiters.TryAdd(waiterId, completion);
        return new(this, jobId, waiterId, waiters, completion.Task);
    }

    internal void SignalCompleted(Guid jobId)
    {
        if (!_completionWaiters.TryRemove(jobId, out var waiters)) return;
        foreach (var completion in waiters.Values) completion.TrySetResult();
    }

    private void Unregister(
        Guid jobId,
        long waiterId,
        ConcurrentDictionary<long, TaskCompletionSource> waiters)
    {
        waiters.TryRemove(waiterId, out _);
        if (waiters.IsEmpty)
            _completionWaiters.TryRemove(new KeyValuePair<
                Guid, ConcurrentDictionary<long, TaskCompletionSource>>(jobId, waiters));
    }

    public void Dispose() => _pending.Dispose();

    internal sealed class CompletionRegistration(
        ExecJobWakeSignal owner,
        Guid jobId,
        long waiterId,
        ConcurrentDictionary<long, TaskCompletionSource> waiters,
        Task completion) : IDisposable
    {
        private int _disposed;
        internal Task Completion { get; } = completion;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Unregister(jobId, waiterId, waiters);
        }
    }
}
