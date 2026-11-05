/// <summary>
/// Cancels an owner's work that no run or job row reaches: background provider calls, compaction, media and diagnostics in
/// this process. Each such piece of work enters here with its own token and leaves when finished. A fence only cancels what
/// is live; starting anything new is refused by the current account state that every admission reads.
/// </summary>
internal sealed class OwnerWorkFence
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, HashSet<CancellationTokenSource>> _live = [];

    internal Scope Enter(Guid owner, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_gate)
        {
            if (!_live.TryGetValue(owner, out var sources)) _live[owner] = sources = [];
            sources.Add(source);
        }
        return new Scope(this, owner, source);
    }

    internal void Cancel(Guid owner)
    {
        CancellationTokenSource[] sources;
        lock (_gate)
        {
            if (!_live.TryGetValue(owner, out var live)) return;
            sources = [.. live];
        }
        // Outside the lock: a cancellation callback may run arbitrary continuations, one of which may leave its scope.
        foreach (var source in sources)
        {
            try { source.Cancel(); }
            catch (ObjectDisposedException) { /* It finished meanwhile. */ }
        }
    }

    private void Leave(Guid owner, CancellationTokenSource source)
    {
        lock (_gate)
        {
            if (_live.TryGetValue(owner, out var live) && live.Remove(source) && live.Count == 0) _live.Remove(owner);
        }
        source.Dispose();
    }

    internal int LiveCount(Guid owner)
    {
        lock (_gate) return _live.TryGetValue(owner, out var live) ? live.Count : 0;
    }

    internal sealed class Scope(OwnerWorkFence fence, Guid owner, CancellationTokenSource source) : IDisposable
    {
        private int _disposed;
        internal CancellationToken Token { get; } = source.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) fence.Leave(owner, source);
        }
    }
}
