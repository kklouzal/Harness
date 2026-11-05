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

    /// <summary>The jobs a worker in this process owns right now; recovery leaves those to it.</summary>
    internal Guid[] ActiveIds()
    {
        lock (_gate) return _entries.Where(entry => entry.Value.Registered).Select(entry => entry.Key).ToArray();
    }

    internal void Cancel(Guid id)
    {
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(id, out entry!))
                _entries[id] = entry = new Entry();
        }
        entry.Source.Cancel();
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
        Entry[] entries;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            entries = [.. _entries.Values];
            _entries.Clear();
        }
        foreach (var entry in entries) entry.Source.Dispose();
    }

    private sealed class Entry
    {
        internal OwnedCancellationSignal Source { get; } = new();
        internal bool Registered { get; set; }
    }
}
