using System.Threading.Channels;
using System.Text;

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
// source replacements are monotonic under the offer gate. A previously
// acknowledged newer mutation cannot be followed by a late obsolete edit.
internal sealed class RunSteeringCoordinator
{
    private const int CompletedTombstoneLimit = 1024;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly HashSet<Guid> _completed = [];
    private readonly Queue<Guid> _completedOrder = [];

    /// <summary>A person's message for this run was stored. What the run waits for may make way for it (ForegroundCommands).</summary>
    internal event Action<Guid>? MessageAccepted;

    internal void NotifyMessageAccepted(Guid runId) => MessageAccepted?.Invoke(runId);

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
        cancellationToken.ThrowIfCancellationRequested();
        var instruction = Offer(runId, requestId, replacementInstruction);
        return instruction is not null && await instruction.Delivery.WaitAsync(cancellationToken);
    }

    internal async Task<bool> TrySteerSourceReplacementAsync(
        Guid runId, string requestId, string replacementInstruction,
        Guid sourceEventId, long mutationRevision, CancellationToken cancellationToken = default)
    {
        if (sourceEventId == Guid.Empty || mutationRevision < 0)
            throw new ArgumentException("Channel replacement source identity is invalid.");
        cancellationToken.ThrowIfCancellationRequested();
        var instruction = Offer(runId, requestId, replacementInstruction, sourceEventId, mutationRevision);
        return instruction is not null && await instruction.Delivery.WaitAsync(cancellationToken);
    }

    private RunSteeringInstruction? Offer(
        Guid runId, string requestId, string content, Guid? sourceEventId = null, long mutationRevision = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (!TextBounds.IsPersistable(content) || !TextBounds.IsPersistable(requestId)
            || requestId.Length > HarnessProviderLimits.MaxToolCallIdLength)
            throw new ArgumentException("Run steering request contains invalid or oversized text.");
        var bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes > HarnessProviderLimits.MaxAggregateContextContentBytes) return null;
        lock (_gate)
        {
            if (_completed.Contains(runId))
                return null;
            if (!_entries.TryGetValue(runId, out var entry))
            {
                entry = new Entry();
                _entries.Add(runId, entry);
            }
            if (sourceEventId is { } source)
            {
                if (entry.SourceEventId is Guid existing && existing != source)
                    throw new InvalidOperationException("A run cannot accept replacements from different channel sources.");
                if (entry.SourceEventId is not null && mutationRevision < entry.GreatestSourceRevision)
                    return null;
                if (entry.SourceEventId is not null && mutationRevision == entry.GreatestSourceRevision
                    && entry.LatestSourceRequestId != requestId)
                    throw new InvalidOperationException("A source revision cannot be offered with a different request identity.");
            }
            if (entry.Offers.TryGetValue(requestId, out var existingOffer))
            {
                if (!string.Equals(existingOffer.Instruction.Content, content, StringComparison.Ordinal)
                    || existingOffer.SourceEventId != sourceEventId
                    || existingOffer.MutationRevision != mutationRevision)
                    throw new InvalidOperationException(
                        "A run steering request ID cannot be reused with different content.");
                return existingOffer.Instruction;
            }
            // Retire only settled superseded replacements. Every admitted
            // additive instruction and the latest exact replay handle remain.
            var retired = entry.Offers.Where(pair => pair.Value.SourceEventId is not null
                         && pair.Value.MutationRevision < mutationRevision
                         && pair.Value.Instruction.Delivery.IsCompleted).Select(pair => pair.Key).ToArray();
            var retirementBytes = retired.Sum(key => entry.Offers[key].ContentBytes);
            if (bytes > HarnessProviderLimits.MaxAggregateContextContentBytes - entry.RetainedBytes + retirementBytes)
                return null;
            foreach (var old in retired)
            {
                entry.RetainedBytes -= entry.Offers[old].ContentBytes;
                entry.Offers.Remove(old);
            }
            var instruction = new RunSteeringInstruction(content);
            var offered = new Offered(instruction, bytes, sourceEventId, mutationRevision);
            entry.Offers.Add(requestId, offered);
            entry.RetainedBytes += bytes;
            if (!entry.Channel.Writer.TryWrite(instruction))
            {
                entry.Offers.Remove(requestId);
                entry.RetainedBytes -= bytes;
                return null;
            }
            if (sourceEventId is not null)
            {
                entry.SourceEventId = sourceEventId;
                entry.GreatestSourceRevision = mutationRevision;
                entry.LatestSourceRequestId = requestId;
            }
            return instruction;
        }
    }

    internal void Complete(Guid runId)
    {
        lock (_gate)
        {
            if (_entries.Remove(runId, out var entry))
            {
                entry.Channel.Writer.TryComplete();
                foreach (var offer in entry.Offers.Values)
                    offer.Instruction.Close();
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
        internal Dictionary<string, Offered> Offers { get; } =
            new(StringComparer.Ordinal);
        internal int RetainedBytes;
        internal Guid? SourceEventId;
        internal long GreatestSourceRevision;
        internal string? LatestSourceRequestId;
    }

    internal sealed record Offered(
        RunSteeringInstruction Instruction, int ContentBytes, Guid? SourceEventId, long MutationRevision);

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
            get { lock (_owner._gate) return _entry.Offers.Values.Any(offer => !offer.Instruction.Delivery.IsCompleted); }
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
