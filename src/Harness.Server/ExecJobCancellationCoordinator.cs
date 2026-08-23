internal sealed class ExecJobCancellationCoordinator : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private bool _disposed;

    internal CancellationTokenSource Register(Guid id, CancellationToken hostToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(id, out var entry))
                _entries[id] = entry = new Entry();
            if (entry.Registered)
                throw new InvalidOperationException($"Background exec job {id} is already registered.");
            entry.Registered = true;
            return CancellationTokenSource.CreateLinkedTokenSource(hostToken, entry.Source.Token);
        }
    }

    internal void Cancel(Guid id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(id, out var entry))
                _entries[id] = entry = new Entry();
            entry.Source.Cancel();
        }
    }

    internal void Complete(Guid id)
    {
        lock (_gate)
        {
            if (_entries.Remove(id, out var entry)) entry.Source.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _entries.Values) entry.Source.Dispose();
            _entries.Clear();
        }
    }

    private sealed class Entry
    {
        internal CancellationTokenSource Source { get; } = new();
        internal bool Registered { get; set; }
    }
}
