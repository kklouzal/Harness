internal sealed class ExecJobWakeSignal : CoalescingWakeSignal
{
    private readonly object _completionGate = new();
    private readonly Dictionary<Guid, Dictionary<long, TaskCompletionSource>> _completionWaiters = [];
    private readonly Dictionary<Guid, Dictionary<long, TaskCompletionSource>> _startedWaiters = [];
    private long _nextWaiterId;

    internal CompletionRegistration RegisterCompletion(Guid jobId) => Register(jobId, _completionWaiters);
    internal CompletionRegistration RegisterStarted(Guid jobId) => Register(jobId, _startedWaiters);

    private CompletionRegistration Register(Guid jobId, Dictionary<Guid, Dictionary<long, TaskCompletionSource>> registry)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_completionGate)
        {
            var waiterId = ++_nextWaiterId;
            if (!registry.TryGetValue(jobId, out var waiters))
                registry.Add(jobId, waiters = []);
            waiters.Add(waiterId, completion);
            return new(this, jobId, waiterId, registry, waiters, completion.Task);
        }
    }

    internal void SignalCompleted(Guid jobId)
    {
        Signal(jobId, _completionWaiters);
        Signal(jobId, _startedWaiters);
    }

    internal void SignalStarted(Guid jobId) => Signal(jobId, _startedWaiters);

    private void Signal(Guid jobId, Dictionary<Guid, Dictionary<long, TaskCompletionSource>> registry)
    {
        lock (_completionGate)
        {
            if (!registry.Remove(jobId, out var waiters)) return;
            // Continuations are asynchronous; completing under this gate cannot run a waiter.
            foreach (var completion in waiters.Values) completion.TrySetResult();
        }
    }

    private void Unregister(
        Guid jobId,
        long waiterId,
        Dictionary<Guid, Dictionary<long, TaskCompletionSource>> registry,
        Dictionary<long, TaskCompletionSource> waiters)
    {
        lock (_completionGate)
        {
            waiters.Remove(waiterId);
            if (waiters.Count == 0 && registry.TryGetValue(jobId, out var current)
                && ReferenceEquals(current, waiters))
                registry.Remove(jobId);
        }
    }

    internal sealed class CompletionRegistration(
        ExecJobWakeSignal owner,
        Guid jobId,
        long waiterId,
        Dictionary<Guid, Dictionary<long, TaskCompletionSource>> registry,
        Dictionary<long, TaskCompletionSource> waiters,
        Task completion) : IDisposable
    {
        private int _disposed;
        internal Task Completion { get; } = completion;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Unregister(jobId, waiterId, registry, waiters);
        }
    }
}
