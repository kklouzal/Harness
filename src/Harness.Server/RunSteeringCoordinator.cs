using System.Threading.Channels;

internal interface IRunSteeringSource
{
    bool HasPendingInput => false;
    IAsyncEnumerable<RunSteeringInstruction> ReadAllAsync(
        CancellationToken cancellationToken);
}

internal sealed class RunSteeringInstruction(string content)
{
    private readonly TaskCompletionSource<bool> _delivery = new(
        TaskCreationOptions.RunContinuationsAsynchronously);

    internal string Content { get; } = content;
    internal Task<bool> Delivery => _delivery.Task;
    internal void Accept() => _delivery.TrySetResult(true);
    internal void Close() => _delivery.TrySetResult(false);
    internal void Reject(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        _delivery.TrySetResult(false);
    }
}

// A run owns one ordered steering lane. Explicit queued follow-ups are additive,
// so Core must never collapse them; replacement edits remain correct because the
// provider observes each replacement in arrival order and the newest one wins.
internal sealed class RunSteeringCoordinator
{
    private const int CompletedTombstoneLimit = 1024;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly HashSet<Guid> _completed = [];
    private readonly Queue<Guid> _completedOrder = [];

    internal Registration Register(Guid runId)
    {
        lock (_gate)
        {
            if (_completed.Contains(runId))
                throw new InvalidOperationException("Run steering lane is closed.");
            if (!_entries.TryGetValue(runId, out var entry))
            {
                entry = new Entry();
                _entries.Add(runId, entry);
            }
            if (entry.Registered)
                throw new InvalidOperationException(
                    "A run steering lane cannot have more than one consumer.");
            entry.Registered = true;
            return new Registration(this, runId, entry);
        }
    }

    internal async Task SteerAsync(
        Guid runId,
        string requestId,
        string replacementInstruction,
        CancellationToken cancellationToken = default)
    {
        if (!await TrySteerAsync(
                runId, requestId, replacementInstruction, cancellationToken))
            throw new InvalidOperationException("Run steering lane is closed.");
    }

    internal async Task<bool> TrySteerAsync(
        Guid runId,
        string requestId,
        string replacementInstruction,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replacementInstruction);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        RunSteeringInstruction instruction;
        lock (_gate)
        {
            if (_completed.Contains(runId))
                return false;
            if (!_entries.TryGetValue(runId, out var entry))
            {
                entry = new Entry();
                _entries.Add(runId, entry);
            }
            if (entry.Offers.TryGetValue(requestId, out instruction!))
            {
                if (!string.Equals(instruction.Content, replacementInstruction,
                        StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "A run steering request ID cannot be reused with different content.");
            }
            else
            {
                instruction = new(replacementInstruction);
                entry.Offers.Add(requestId, instruction);
                if (!entry.Channel.Writer.TryWrite(instruction))
                {
                    entry.Offers.Remove(requestId);
                    throw new InvalidOperationException("Run steering lane is closed.");
                }
            }
        }
        return await instruction.Delivery.WaitAsync(cancellationToken);
    }

    internal void Complete(Guid runId)
    {
        lock (_gate)
        {
            if (_entries.Remove(runId, out var entry))
            {
                entry.Channel.Writer.TryComplete();
                foreach (var instruction in entry.Offers.Values)
                    instruction.Close();
                while (entry.Channel.Reader.TryRead(out var instruction))
                    instruction.Close();
            }
            if (_completed.Add(runId))
            {
                _completedOrder.Enqueue(runId);
                while (_completedOrder.Count > CompletedTombstoneLimit)
                    _completed.Remove(_completedOrder.Dequeue());
            }
        }
    }

    internal int EntryCount
    {
        get { lock (_gate) return _entries.Count; }
    }

    private void Release(Guid runId, Entry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(runId, out var current)
                && ReferenceEquals(current, entry))
                entry.Registered = false;
        }
    }

    internal sealed class Entry
    {
        internal Channel<RunSteeringInstruction> Channel { get; } =
            System.Threading.Channels.Channel
            .CreateUnbounded<RunSteeringInstruction>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
        internal bool Registered { get; set; }
        internal Dictionary<string, RunSteeringInstruction> Offers { get; } =
            new(StringComparer.Ordinal);
    }

    internal sealed class Registration : IRunSteeringSource, IDisposable
    {
        private readonly RunSteeringCoordinator _owner;
        private readonly Guid _runId;
        private readonly Entry _entry;
        private int _disposed;

        internal Registration(RunSteeringCoordinator owner, Guid runId, Entry entry)
        {
            _owner = owner;
            _runId = runId;
            _entry = entry;
        }

        public bool HasPendingInput
        {
            get { lock (_owner._gate) return _entry.Offers.Values.Any(offer => !offer.Delivery.IsCompleted); }
        }

        public IAsyncEnumerable<RunSteeringInstruction> ReadAllAsync(
            CancellationToken cancellationToken) =>
            _entry.Channel.Reader.ReadAllAsync(cancellationToken);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _owner.Release(_runId, _entry);
        }
    }
}
