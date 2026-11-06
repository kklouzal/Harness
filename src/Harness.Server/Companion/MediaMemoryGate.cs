/// <summary>
/// The global bound on media held in server memory at once (review/companion-20261102/media-ceiling.md).
/// One file at the ceiling costs about 770 MiB to upload and 1.5 GiB to view, and an upload also spools
/// into the 1 GiB memory-backed <c>/tmp</c>, all against a 4 GiB container limit. Without this, four large
/// files at once could get the server killed with every run on it. A request names its file's size, waits
/// in order for a bounded time, and is otherwise refused with <see cref="NodeErrors.MediaBusy"/>, which
/// is retryable. A file below the budget always fits eventually, so a lone file at the ceiling is unaffected.
/// </summary>
internal sealed class MediaMemoryGate(long budgetBytes = MediaMemoryGate.DefaultBudgetBytes, int maximumWaiters = MediaMemoryGate.DefaultMaximumWaiters, TimeProvider? time = null)
{
    // Two files at the ceiling, as uploads with their multipart overhead. Their measured cost leaves room for
    // the server itself, and their spool stays near half of /tmp.
    internal const long DefaultBudgetBytes = 2 * AttachmentLimits.MaxMultipartBytes;
    // The budget counts file bytes at the costliest step it was sized for, a view: about 1.46 GiB for a file at the
    // ceiling, so two views stay near 2.9 GiB. A step that costs more memory per file byte leases WeightOfCost of its
    // measured cost instead of its file's size (a Cloak download: CloakDownloadMemory), so it bounds no less.
    internal const long CeilingViewCostBytes = 1460L * 1024 * 1024;

    /// <summary>The weight that bounds a step costing <paramref name="memoryBytes"/> as the budget bounds a view.</summary>
    internal static long WeightOfCost(long memoryBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(memoryBytes);
        return checked(memoryBytes * AttachmentLimits.MediaCeilingBytes + CeilingViewCostBytes - 1) / CeilingViewCostBytes;
    }

    internal const int DefaultMaximumWaiters = 32;
    internal const int RetryAfterSeconds = 15;
    // A browser or model waits this long for a turn before being told to retry.
    internal static readonly TimeSpan RequestWait = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ToolWait = TimeSpan.FromSeconds(30);
    // No one is watching a channel message, and it retries; a bound still keeps it from waiting forever.
    internal static readonly TimeSpan BackgroundWait = TimeSpan.FromMinutes(5);
    // A channel send then waits up to 2 minutes for its outcome, inside its outbox row's 3-minute lease.
    internal static readonly TimeSpan ChannelSendWait = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private long _held;

    internal long HeldBytes { get { lock (_lock) return _held; } }

    private sealed record Waiter(long Bytes, TaskCompletionSource<Lease> Grant);

    /// <summary>A lease, or null when the wait ended or too many are already waiting.</summary>
    internal async Task<Lease?> AcquireAsync(long bytes, TimeSpan wait, CancellationToken cancellationToken)
    {
        // A file above the budget still runs, alone: refusing it forever would hide a configuration error.
        var weight = Math.Clamp(bytes, 1, budgetBytes);
        LinkedListNode<Waiter> node;
        lock (_lock)
        {
            if (_waiters.Count == 0 && _held + weight <= budgetBytes)
            {
                _held += weight;
                return new(this, weight);
            }
            if (_waiters.Count >= maximumWaiters) return null;
            node = _waiters.AddLast(new Waiter(weight, new(TaskCreationOptions.RunContinuationsAsynchronously)));
        }
        try { return await node.Value.Grant.Task.WaitAsync(wait, _time, cancellationToken); }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            lock (_lock)
            {
                if (node.List is not null)
                {
                    _waiters.Remove(node);
                    // This waiter may have been what kept a smaller file behind it waiting.
                    GrantInOrder();
                    if (exception is OperationCanceledException) throw;
                    return null;
                }
            }
            // It was granted as the wait ended: give it back, since the caller is leaving.
            node.Value.Grant.Task.Result.Dispose();
            if (exception is OperationCanceledException) throw;
            return null;
        }
    }

    private void Release(long weight)
    {
        lock (_lock)
        {
            _held -= weight;
            GrantInOrder();
        }
    }

    // First come, first served, so a stream of small files cannot starve a large one.
    private void GrantInOrder()
    {
        while (_waiters.First is { } first && _held + first.Value.Bytes <= budgetBytes)
        {
            _waiters.RemoveFirst();
            _held += first.Value.Bytes;
            first.Value.Grant.TrySetResult(new(this, first.Value.Bytes));
        }
    }

    internal sealed class Lease(MediaMemoryGate gate, long weight) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release(weight);
        }
    }

    internal string BusyMessage(long bytes) =>
        $"The server is already holding {MediaLimits.Describe(budgetBytes)} of media in memory for other uploads and views, and this " +
        $"{MediaLimits.Describe(bytes)} file did not get a turn in time. Nothing was read or sent. Retry shortly.";
}

/// <summary>
/// What one run holds. A viewed file stays in memory as a tool result until the model's next request has
/// been served, well after the tool returned, so its lease lasts until then.
/// </summary>
internal sealed class MediaMemoryLeases : IDisposable
{
    private readonly object _lock = new();
    private readonly List<MediaMemoryGate.Lease> _held = [];

    internal void Hold(MediaMemoryGate.Lease lease)
    {
        lock (_lock) _held.Add(lease);
    }

    internal void ReleaseAll()
    {
        MediaMemoryGate.Lease[] held;
        lock (_lock)
        {
            held = [.. _held];
            _held.Clear();
        }
        foreach (var lease in held) lease.Dispose();
    }

    public void Dispose() => ReleaseAll();
}
