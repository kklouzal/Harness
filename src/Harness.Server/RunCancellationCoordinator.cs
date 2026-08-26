internal sealed class RunCancellationCoordinator : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private bool _disposed;

    internal Registration Register(Guid runId, CancellationToken hostToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(runId, out var entry))
            {
                entry = new Entry();
                _entries.Add(runId, entry);
            }

            var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken, entry.Source.Token);
            entry.RegistrationCount++;
            return new Registration(this, runId, entry, linked);
        }
    }

    internal void Cancel(Guid runId)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (!_entries.TryGetValue(runId, out var entry))
            {
                entry = new Entry();
                _entries.Add(runId, entry);
            }

            entry.Source.Cancel();
        }
    }

    private void Complete(Guid runId, Entry entry)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(runId, out var current) || !ReferenceEquals(current, entry)) return;

            entry.RegistrationCount--;
            if (entry.RegistrationCount == 0)
            {
                _entries.Remove(runId);
                entry.Source.Dispose();
            }
        }
    }

    internal int EntryCount
    {
        get
        {
            lock (_gate) return _entries.Count;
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

    internal sealed class Entry
    {
        internal CancellationTokenSource Source { get; } = new();
        internal int RegistrationCount { get; set; }
    }

    internal sealed class Registration : IDisposable
    {
        private readonly RunCancellationCoordinator _owner;
        private readonly Guid _runId;
        private readonly Entry _entry;
        private readonly CancellationTokenSource _linked;
        private int _disposed;

        internal Registration(RunCancellationCoordinator owner, Guid runId, Entry entry, CancellationTokenSource linked)
        {
            _owner = owner;
            _runId = runId;
            _entry = entry;
            _linked = linked;
        }

        internal CancellationToken Token => _linked.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _linked.Dispose();
            _owner.Complete(_runId, _entry);
        }
    }
}
