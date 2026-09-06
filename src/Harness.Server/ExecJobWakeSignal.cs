internal sealed class ExecJobWakeSignal : CoalescingWakeSignal
{
    private readonly object _completionGate = new();
    private readonly Dictionary<Guid, Dictionary<long, TaskCompletionSource>> _completionWaiters = [];
    private long _nextWaiterId;

    internal CompletionRegistration RegisterCompletion(Guid jobId)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_completionGate)
        {
            var waiterId = ++_nextWaiterId;
            if (!_completionWaiters.TryGetValue(jobId, out var waiters))
                _completionWaiters.Add(jobId, waiters = []);
            waiters.Add(waiterId, completion);
            return new(this, jobId, waiterId, waiters, completion.Task);
        }
    }

    internal void SignalCompleted(Guid jobId)
    {
        lock (_completionGate)
        {
            if (!_completionWaiters.Remove(jobId, out var waiters)) return;
            // Continuations are asynchronous; completing under this gate cannot run a waiter.
            foreach (var completion in waiters.Values) completion.TrySetResult();
        }
    }

    private void Unregister(
        Guid jobId,
        long waiterId,
        Dictionary<long, TaskCompletionSource> waiters)
    {
        lock (_completionGate)
        {
            waiters.Remove(waiterId);
            if (waiters.Count == 0 && _completionWaiters.TryGetValue(jobId, out var current)
                && ReferenceEquals(current, waiters))
                _completionWaiters.Remove(jobId);
        }
    }

    internal sealed class CompletionRegistration(
        ExecJobWakeSignal owner,
        Guid jobId,
        long waiterId,
        Dictionary<long, TaskCompletionSource> waiters,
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
