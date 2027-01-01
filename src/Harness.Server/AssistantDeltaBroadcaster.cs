using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Channels;

internal sealed class AssistantDeltaBroadcaster : IDisposable
{
    internal const int MaxSubscribersPerConversation = 8;
    internal const int SubscriberCapacity = 32;
    // The most one delta event carries. A longer text (the partial a resumed run shows again, a provider that sends its
    // whole reply at once) reaches each subscriber as the stream's snapshot instead, like a stream it fell behind on.
    internal const int MaxDeltaBytes = 65_536;

    private readonly ConcurrentDictionary<ConversationKey, Hub> _hubs = new();
    private readonly object _hubLifecycleGate = new();
    private readonly Action? _beforeIdleHubRemoval;
    private readonly MemoryIndexWakeSignal? _indexWake;
    private int _disposed;

    // The conversations whose durable state changed last, each with the number of its last change; an older one counts as
    // changed at _forgottenChanges. Numbers belong to this process: the versions made of them name it.
    internal const int MaxRememberedChanges = 4096;
    private readonly string _changesOf = Guid.NewGuid().ToString("N");
    private readonly object _changesGate = new();
    private readonly Dictionary<ConversationKey, long> _lastChange = [];
    private long _changes;
    private long _forgottenChanges;

    /// <summary>
    /// Taken before a read of a conversation's durable state, this says what the read holds: every change notified until
    /// then. A read holds all of a conversation's changes when its version is not below <see cref="LastChange"/>.
    /// </summary>
    internal string ReadVersion() { lock (_changesGate) return Version(_changes); }

    /// <summary>The version of the conversation's last notified change; whatever is notified later reaches a subscriber
    /// that subscribed before it asked.</summary>
    internal string LastChange(Guid ownerUserId, Guid conversationId)
    {
        lock (_changesGate)
            return Version(_lastChange.GetValueOrDefault(new(ownerUserId, conversationId), _forgottenChanges));
    }

    private string Version(long change) => $"{_changesOf}.{change}";

    private void RecordChange(ConversationKey key)
    {
        lock (_changesGate)
        {
            _changes++;
            if (_lastChange.Count >= MaxRememberedChanges && !_lastChange.ContainsKey(key))
            {
                _lastChange.Clear();
                _forgottenChanges = _changes;
            }
            _lastChange[key] = _changes;
        }
    }

    /// <summary>The voice side's view of running replies (ChannelVoiceLiveReplies); calls are cheap and never block.</summary>
    internal IAssistantSpeechTap? SpeechTap { get; set; }

    public AssistantDeltaBroadcaster()
    {
    }

    public AssistantDeltaBroadcaster(MemoryIndexWakeSignal indexWake)
    {
        _indexWake = indexWake;
    }

    internal AssistantDeltaBroadcaster(Action beforeIdleHubRemoval)
    {
        _beforeIdleHubRemoval = beforeIdleHubRemoval;
    }

    internal bool Start(Guid ownerUserId, Guid conversationId, Guid runId)
    {
        lock (_hubLifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            var key = new ConversationKey(ownerUserId, conversationId);
            var hub = _hubs.GetOrAdd(key, value => new Hub(this, value));
            if (!hub.Start(runId)) return false;
            SpeechTap?.RunStarted(ownerUserId, conversationId, runId);
            return true;
        }
    }

    internal void Publish(Guid ownerUserId, Guid conversationId, Guid runId, string text)
        => Publish(ownerUserId, conversationId, runId, text, false);

    internal void PublishReasoning(Guid ownerUserId, Guid conversationId, Guid runId, string text)
        => Publish(ownerUserId, conversationId, runId, text, true);

    internal void PublishProviderProgress(
        Guid ownerUserId,
        Guid conversationId,
        Guid runId,
        HarnessProviderProgress progress)
    {
        ProviderTelemetryContract.ValidateProgress(progress);
        if (_hubs.TryGetValue(new(ownerUserId, conversationId), out var hub))
            hub.PublishProviderProgress(runId, progress);
    }

    internal void PublishToolProgress(Guid ownerUserId, Guid conversationId, Guid runId, Guid toolExecutionId, McpProgress progress)
    {
        if (_hubs.TryGetValue(new(ownerUserId, conversationId), out var hub))
            hub.PublishToolProgress(runId, toolExecutionId, progress);
    }

    internal void PublishToolCallStarted(
        Guid ownerUserId,
        Guid conversationId,
        Guid runId,
        HarnessToolCallStart call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (_hubs.TryGetValue(new(ownerUserId, conversationId), out var hub))
            hub.PublishToolCallStarted(runId, call);
    }

    /// <summary>A piece of a call the provider is still writing (<see cref="LiveToolCalls"/>).</summary>
    internal void PublishToolCallDelta(Guid ownerUserId, Guid conversationId, Guid runId, HarnessToolCallDelta delta)
    {
        if (_hubs.TryGetValue(new(ownerUserId, conversationId), out var hub))
            hub.PublishToolCallDelta(runId, delta);
    }

    internal void AcknowledgeToolCallStarted(
        Guid ownerUserId,
        Guid conversationId,
        Guid runId,
        string providerCallId)
    {
        if (_hubs.TryGetValue(new(ownerUserId, conversationId), out var hub))
            hub.AcknowledgeToolCallStarted(runId, providerCallId);
        SpeechTap?.ToolCall(runId, providerCallId);
    }

    private void Publish(Guid ownerUserId, Guid conversationId, Guid runId, string text, bool reasoning)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!_hubs.TryGetValue(new(ownerUserId, conversationId), out var hub)) return;
        hub.Publish(runId, text, reasoning);
        if (!reasoning) SpeechTap?.Text(runId, text);
    }

    internal Subscription? Subscribe(Guid ownerUserId, Guid conversationId, bool trackDurableToolChanges = false)
    {
        lock (_hubLifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            var key = new ConversationKey(ownerUserId, conversationId);
            var hub = _hubs.GetOrAdd(key, value => new Hub(this, value));
            var subscription = hub.Subscribe(trackDurableToolChanges);
            if (subscription is null) RemoveIfIdle(key, hub);
            return subscription;
        }
    }

    // Callers notify after their commit, so a stream that reloads sees the change; the memory index worker woken here
    // reads it the same way. That worker serves a signal no sooner than its former poll interval after its last idle pass
    // (CoalescingWakeSignal.WaitIdleAsync), so a busy conversation costs it no more than polling did.
    internal void NotifyDurableStateChanged(Guid ownerUserId, Guid conversationId, Guid? toolExecutionId = null)
    {
        _indexWake?.Signal();
        var key = new ConversationKey(ownerUserId, conversationId);
        // Before the subscribers hear of it: one that is not among them yet finds it recorded.
        RecordChange(key);
        if (_hubs.TryGetValue(key, out var hub))
            hub.NotifyDurableStateChanged(toolExecutionId);
        SpeechTap?.Changed(ownerUserId, conversationId);
    }

    /// <summary>
    /// Ends the provider turn's transient stream. <paramref name="kept"/>: its text was saved as the run's output (a turn
    /// with tool calls, the output before a native tool call, a reply cut at the output limit); otherwise the turn is
    /// retried, regenerated or rejected, and its text may be streamed again. The calls it was writing end with it, unless
    /// <paramref name="callsGoOn"/>: a native provider can still be writing the next call when one is recorded.
    /// </summary>
    internal void ResetProviderTurn(Guid ownerUserId, Guid conversationId, Guid runId, bool kept = false, bool callsGoOn = false)
    {
        if (_hubs.TryGetValue(new(ownerUserId, conversationId), out var hub))
            hub.ResetProviderTurn(runId, kept, callsGoOn);
        SpeechTap?.TurnEnded(runId, kept);
    }

    internal void Complete(Guid ownerUserId, Guid conversationId, Guid runId)
    {
        var key = new ConversationKey(ownerUserId, conversationId);
        if (_hubs.TryGetValue(key, out var hub))
        {
            hub.Complete(runId);
            RemoveIfIdle(key, hub);
        }
        SpeechTap?.StreamEnded(runId);
    }

    private void RemoveIfIdle(ConversationKey key, Hub hub)
    {
        lock (_hubLifecycleGate)
        {
            if (!hub.IsIdle) return;
            _beforeIdleHubRemoval?.Invoke();
            _hubs.TryRemove(new KeyValuePair<ConversationKey, Hub>(key, hub));
        }
    }

    public void Dispose()
    {
        lock (_hubLifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var pair in _hubs)
                if (_hubs.TryRemove(pair)) pair.Value.Dispose();
        }
    }

    internal sealed record DeltaEvent(
        Guid ConversationId,
        Guid RunId,
        long Sequence,
        string? Text,
        bool Reset,
        bool Complete,
        bool Reasoning = false,
        [property: JsonIgnore] long Boundary = 0);
    internal sealed record ToolCallStartedEvent(
        Guid ConversationId,
        Guid RunId,
        long Sequence,
        string ProviderCallId,
        string Name);
    /// <summary>Progress of one running tool execution (MCP progress notifications), latest wins.</summary>
    internal sealed record ToolProgressEvent(
        Guid ConversationId,
        Guid RunId,
        long Sequence,
        Guid ToolExecutionId,
        double Progress,
        double? Total,
        string? Message);

    internal sealed record ProviderProgressEvent(
        Guid ConversationId,
        Guid RunId,
        long Sequence,
        HarnessProviderProgress? Progress,
        bool Reset,
        [property: JsonIgnore] long Boundary = 0,
        [property: JsonIgnore] int PrecedingDeltaResetCount = 0);

    /// <summary>A subscriber's latest-value stream: a reset is delivered first, then only the newest item.</summary>
    internal sealed class LatestEventStream<T> where T : class
    {
        private readonly object _gate = new();
        private readonly Channel<bool> _available = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropWrite,
                AllowSynchronousContinuations = false
            });
        private T? _reset;
        private T? _latest;
        private bool _completed;

        internal void WriteLatest(T item)
        {
            lock (_gate)
            {
                if (_completed) return;
                _latest = item;
                _available.Writer.TryWrite(true);
            }
        }

        internal void WriteReset(T item)
        {
            lock (_gate)
            {
                if (_completed) return;
                _reset = item;
                _latest = null;
                _available.Writer.TryWrite(true);
            }
        }

        internal bool TryRead(out T item)
        {
            lock (_gate)
            {
                if (_reset is not null)
                {
                    item = _reset;
                    _reset = null;
                }
                else if (_latest is not null)
                {
                    item = _latest;
                    _latest = null;
                }
                else
                {
                    item = null!;
                    return false;
                }
                _available.Reader.TryRead(out _);
                return true;
            }
        }

        internal async ValueTask<T> ReadAsync(
            CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (TryRead(out var item)) return item;
                await _available.Reader.ReadAsync(cancellationToken);
            }
        }

        internal void Complete()
        {
            lock (_gate)
            {
                if (_completed) return;
                _completed = true;
                _available.Writer.TryComplete();
            }
        }
    }

    internal sealed class Subscription : IDisposable
    {
        private readonly Hub _hub;
        private readonly Guid _id;
        private int _disposed;

        internal Subscription(
            Hub hub,
            Guid id,
            ChannelReader<DeltaEvent> reader,
            ChannelReader<ToolCallStartedEvent> toolCalls,
            LatestEventStream<ProviderProgressEvent> providerProgress,
            LatestEventStream<ToolProgressEvent> toolProgress,
            LiveToolCalls.Viewer liveToolCalls,
            ChannelReader<bool> durableStateChanges)
        {
            _hub = hub;
            _id = id;
            Reader = reader;
            ToolCalls = toolCalls;
            ProviderProgress = providerProgress;
            ToolProgress = toolProgress;
            LiveToolCalls = liveToolCalls;
            DurableStateChanges = durableStateChanges;
        }

        internal ChannelReader<DeltaEvent> Reader { get; }
        internal ChannelReader<ToolCallStartedEvent> ToolCalls { get; }
        internal LatestEventStream<ProviderProgressEvent> ProviderProgress { get; }
        internal LatestEventStream<ToolProgressEvent> ToolProgress { get; }
        internal LiveToolCalls.Viewer LiveToolCalls { get; }
        internal ChannelReader<bool> DurableStateChanges { get; }
        internal Guid[]? TakeChangedTools() => _hub.TakeChangedTools(_id);
        // The hub's current provider-turn boundary. A read item with an older boundary is
        // superseded even when the reader has not yet observed the newer reset: channel reads
        // complete asynchronously, so a reset can be published before its read task completes.
        internal long CurrentBoundary => _hub.Boundary;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _hub.Unsubscribe(_id);
        }
    }

    internal sealed class Hub(AssistantDeltaBroadcaster owner, ConversationKey key) : IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, Subscriber> _subscribers = [];
        internal long Boundary { get { lock (_gate) return _boundary; } }
        private Guid? _runId;
        private long _sequence;
        private long _reasoningSequence;
        private long _toolCallSequence;
        private long _providerProgressSequence;
        private long _toolProgressSequence;
        private ToolProgressEvent? _toolProgress;
        private long _boundary;
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _reasoningText = new();
        private readonly Dictionary<string, ToolCallStartedEvent> _toolCallStarts =
            new(StringComparer.Ordinal);
        private readonly LiveToolCalls _liveToolCalls = new(key.ConversationId);
        private ProviderProgressEvent? _providerProgress;
        private int _textBytes;
        private int _reasoningTextBytes;
        private bool _reasoningStarted;
        // Reasoning started in any provider turn of this run, not only the current one.
        private bool _reasoningInRun;
        private bool _disposed;

        internal bool IsIdle
        {
            get { lock (_gate) return _runId is null && _subscribers.Count == 0; }
        }

        internal bool Start(Guid runId)
        {
            lock (_gate)
            {
                if (_disposed || _runId is not null) return false;
                _runId = runId;
                _sequence = 0;
                _reasoningSequence = 0;
                _toolCallSequence = 0;
                _providerProgressSequence = 0;
                _toolProgressSequence = 0;
                _text.Clear();
                _reasoningText.Clear();
                _toolCallStarts.Clear();
                _providerProgress = null;
                _toolProgress = null;
                _textBytes = 0;
                _reasoningTextBytes = 0;
                _reasoningStarted = false;
                _reasoningInRun = false;
                _boundary++;
                Broadcast(new DeltaEvent(
                    key.ConversationId, runId, 0, null, true, false,
                    Boundary: _boundary));
                return true;
            }
        }

        internal Subscription? Subscribe(bool trackDurableToolChanges)
        {
            lock (_gate)
            {
                if (_disposed || _subscribers.Count >= MaxSubscribersPerConversation) return null;
                var id = Guid.NewGuid();
                var channel = Channel.CreateBounded<DeltaEvent>(new BoundedChannelOptions(SubscriberCapacity)
                {
                    SingleReader = false,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false
                });
                var durableStateChanges = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
                {
                    SingleReader = false,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropWrite,
                    AllowSynchronousContinuations = false
                });
                var toolCalls = Channel.CreateBounded<ToolCallStartedEvent>(new BoundedChannelOptions(SubscriberCapacity)
                {
                    SingleReader = false,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropWrite,
                    AllowSynchronousContinuations = false
                });
                var providerProgress = new LatestEventStream<ProviderProgressEvent>();
                var toolProgress = new LatestEventStream<ToolProgressEvent>();
                var liveToolCalls = _liveToolCalls.Watch();
                _subscribers.Add(id, new Subscriber(
                    channel, toolCalls, providerProgress, toolProgress, liveToolCalls, durableStateChanges, trackDurableToolChanges));
                if (_runId is Guid runId)
                {
                    channel.Writer.TryWrite(new DeltaEvent(
                        key.ConversationId, runId, _sequence, Snapshot(_text), true, false,
                        Boundary: _boundary));
                    if (_reasoningStarted)
                        channel.Writer.TryWrite(new DeltaEvent(
                            key.ConversationId, runId, _reasoningSequence,
                            Snapshot(_reasoningText), true, false, true, _boundary));
                    foreach (var toolCall in _toolCallStarts.Values.OrderBy(call => call.Sequence))
                        toolCalls.Writer.TryWrite(toolCall);
                    if (_providerProgress is not null)
                        providerProgress.WriteLatest(_providerProgress);
                    if (_toolProgress is not null)
                        toolProgress.WriteLatest(_toolProgress);
                }
                return new Subscription(
                    this, id, channel.Reader, toolCalls.Reader,
                    providerProgress, toolProgress, liveToolCalls, durableStateChanges.Reader);
            }
        }

        internal void PublishProviderProgress(Guid runId, HarnessProviderProgress progress)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                var item = new ProviderProgressEvent(
                    key.ConversationId, runId, ++_providerProgressSequence, progress, false,
                    _boundary);
                _providerProgress = item;
                foreach (var subscriber in _subscribers.Values)
                    subscriber.ProviderProgress.WriteLatest(item);
            }
        }

        internal void PublishToolProgress(Guid runId, Guid toolExecutionId, McpProgress progress)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                var item = new ToolProgressEvent(key.ConversationId, runId, ++_toolProgressSequence, toolExecutionId,
                    progress.Progress, progress.Total, progress.Message);
                _toolProgress = item;
                foreach (var subscriber in _subscribers.Values)
                    subscriber.ToolProgress.WriteLatest(item);
            }
        }

        internal void PublishToolCallStarted(Guid runId, HarnessToolCallStart call)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                if (_toolCallStarts.TryGetValue(call.CallId, out var existing))
                {
                    if (existing.Name != call.Name)
                        throw new InvalidOperationException(
                            "Provider changed an active tool-call start notification.");
                    return;
                }
                // This is best-effort activity UI, not the durable tool ledger. Bound retained
                // previews per active provider turn; the PostgreSQL snapshot remains complete.
                if (_toolCallStarts.Count >= SubscriberCapacity) return;

                var started = new ToolCallStartedEvent(
                    key.ConversationId, runId, ++_toolCallSequence,
                    call.CallId, call.Name);
                _toolCallStarts.Add(call.CallId, started);
                foreach (var subscriber in _subscribers.Values)
                    subscriber.ToolCalls.Writer.TryWrite(started);
            }
        }

        internal void PublishToolCallDelta(Guid runId, HarnessToolCallDelta delta)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                _liveToolCalls.Write(runId, delta);
            }
        }

        internal void AcknowledgeToolCallStarted(Guid runId, string providerCallId)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                _toolCallStarts.Remove(providerCallId);
                _liveToolCalls.End(providerCallId);
            }
        }

        internal void NotifyDurableStateChanged(Guid? toolExecutionId)
        {
            lock (_gate)
            {
                if (_disposed) return;
                foreach (var subscriber in _subscribers.Values)
                {
                    subscriber.RecordDurableChange(toolExecutionId);
                    subscriber.DurableStateChanges.Writer.TryWrite(true);
                }
            }
        }

        // The channel is only a coalescing wake. Read the sticky change summary
        // under the same lock used to publish it, before reading the database.
        internal Guid[]? TakeChangedTools(Guid id)
        {
            lock (_gate)
                return _subscribers.TryGetValue(id, out var subscriber) ? subscriber.TakeChangedTools() : null;
        }

        internal void ResetProviderTurn(Guid runId, bool kept, bool callsGoOn)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                if (!callsGoOn) _liveToolCalls.EndAll(kept);
                var hadReasoning = _reasoningStarted;
                _sequence = 0;
                _reasoningSequence = 0;
                _toolCallSequence = 0;
                _providerProgressSequence = 0;
                _toolProgressSequence = 0;
                _text.Clear();
                _reasoningText.Clear();
                _toolCallStarts.Clear();
                _providerProgress = null;
                _toolProgress = null;
                _textBytes = 0;
                _reasoningTextBytes = 0;
                _reasoningStarted = false;
                _boundary++;

                var answerReset = new DeltaEvent(
                    key.ConversationId, runId, 0, null, true, false,
                    Boundary: _boundary);
                var reasoningReset = hadReasoning
                    ? new DeltaEvent(
                        key.ConversationId, runId, 0, null, true, false, true, _boundary)
                    : null;
                var progressReset = new ProviderProgressEvent(
                    key.ConversationId, runId, 0, null, true,
                    _boundary, hadReasoning ? 2 : 1);
                foreach (var subscriber in _subscribers.Values)
                {
                    while (subscriber.Channel.Reader.TryRead(out _)) { }
                    WriteReset(subscriber, answerReset);
                    if (reasoningReset is not null) WriteReset(subscriber, reasoningReset);
                    subscriber.ProviderProgress.WriteReset(progressReset);
                    subscriber.Dropped = false;
                }
            }
        }

        internal void Publish(Guid runId, string text, bool reasoning)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                var accumulated = reasoning ? _reasoningText : _text;
                var maxBytes = reasoning
                    ? HarnessProviderLimits.MaxReasoningContentBytes
                    : HarnessProviderLimits.MaxAssistantContentBytes;
                var accumulatedBytes = reasoning ? _reasoningTextBytes : _textBytes;
                var textBytes = Encoding.UTF8.GetByteCount(text);
                if (textBytes > maxBytes - accumulatedBytes)
                    throw new InvalidOperationException(
                        $"Assistant replay snapshot exceeded the {maxBytes}-byte UTF-8 parser limit.");
                if (reasoning && !_reasoningStarted)
                {
                    _reasoningStarted = true;
                    _reasoningInRun = true;
                    Broadcast(new DeltaEvent(
                        key.ConversationId, runId, 0, null, true, false, true, _boundary));
                }
                accumulated.Append(text);
                if (reasoning) _reasoningTextBytes += textBytes;
                else _textBytes += textBytes;
                var sequence = reasoning ? ++_reasoningSequence : ++_sequence;
                var item = new DeltaEvent(
                    key.ConversationId, runId, sequence, text, false, false, reasoning,
                    _boundary);
                foreach (var subscriber in _subscribers.Values)
                {
                    if (subscriber.Dropped || textBytes > MaxDeltaBytes)
                    {
                        SendSnapshot(subscriber, runId);
                        continue;
                    }
                    if (!subscriber.Channel.Writer.TryWrite(item)) subscriber.Dropped = true;
                }
            }
        }

        internal void Complete(Guid runId)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                _liveToolCalls.EndAll(kept: false);
                _boundary++;
                DeltaEvent? reasoningCompletion = _reasoningStarted
                    ? new DeltaEvent(
                        key.ConversationId, runId, ++_reasoningSequence,
                        null, true, true, true, _boundary)
                    : null;
                var answerCompletion = new DeltaEvent(
                    key.ConversationId, runId, ++_sequence, null, true, true,
                    Boundary: _boundary);
                var progressReset = new ProviderProgressEvent(
                    key.ConversationId, runId, ++_providerProgressSequence, null, true,
                    _boundary, reasoningCompletion is null ? 1 : 2);
                foreach (var subscriber in _subscribers.Values)
                    subscriber.ProviderProgress.WriteReset(progressReset);
                BroadcastCompletion(reasoningCompletion, answerCompletion);
                _runId = null;
                _sequence = 0;
                _reasoningSequence = 0;
                _toolCallSequence = 0;
                _providerProgressSequence = 0;
                _toolProgressSequence = 0;
                _text.Clear();
                _reasoningText.Clear();
                _toolCallStarts.Clear();
                _providerProgress = null;
                _toolProgress = null;
                _textBytes = 0;
                _reasoningTextBytes = 0;
                _reasoningStarted = false;
            }
        }

        private void Broadcast(DeltaEvent item)
        {
            foreach (var subscriber in _subscribers.Values)
                if (!subscriber.Channel.Writer.TryWrite(item)) subscriber.Dropped = true;
        }

        private void SendSnapshot(Subscriber subscriber, Guid runId)
        {
            while (subscriber.Channel.Reader.TryRead(out _)) { }
            WriteReset(subscriber, new DeltaEvent(
                key.ConversationId, runId, _sequence, Snapshot(_text), true, false,
                Boundary: _boundary));
            // The emptied queue can have held the reset that clears the previous turn's reasoning, so a turn that has none
            // yet still sends its (empty) reasoning.
            if (_reasoningInRun)
                WriteReset(subscriber, new DeltaEvent(
                    key.ConversationId, runId, _reasoningSequence,
                    Snapshot(_reasoningText), true, false, true, _boundary));
            subscriber.Dropped = false;
        }

        // A subscriber that cannot take the completions gets them as resets carrying the whole text. The
        // text is copied only once one needs it: a run's reply can be megabytes.
        private void BroadcastCompletion(DeltaEvent? reasoningCompletion, DeltaEvent answerCompletion)
        {
            string? reasoningSnapshot = null;
            string? answerSnapshot = null;
            foreach (var subscriber in _subscribers.Values)
            {
                var reasoningDelivered = reasoningCompletion is null || subscriber.Channel.Writer.TryWrite(reasoningCompletion);
                if (subscriber.Dropped || !reasoningDelivered || !subscriber.Channel.Writer.TryWrite(answerCompletion))
                {
                    while (subscriber.Channel.Reader.TryRead(out _)) { }
                    if (reasoningCompletion is not null)
                        WriteReset(subscriber, reasoningCompletion with { Text = reasoningSnapshot ??= Snapshot(_reasoningText) });
                    WriteReset(subscriber, answerCompletion with { Text = answerSnapshot ??= Snapshot(_text) });
                }
                subscriber.Dropped = false;
            }
        }

        private static void WriteReset(Subscriber subscriber, DeltaEvent item)
        {
            if (!subscriber.Channel.Writer.TryWrite(item))
                throw new InvalidOperationException("Could not deliver the assistant stream reset.");
        }

        private static string Snapshot(StringBuilder content) => content.ToString();

        internal void Unsubscribe(Guid id)
        {
            lock (_gate)
            {
                if (_subscribers.Remove(id, out var subscriber))
                {
                    subscriber.Channel.Writer.TryComplete();
                    subscriber.ToolCalls.Writer.TryComplete();
                    subscriber.ProviderProgress.Complete();
                    subscriber.ToolProgress.Complete();
                    _liveToolCalls.Leave(subscriber.LiveToolCalls);
                    subscriber.DurableStateChanges.Writer.TryComplete();
                }
            }
            owner.RemoveIfIdle(key, this);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var subscriber in _subscribers.Values)
                {
                    subscriber.Channel.Writer.TryComplete();
                    subscriber.ToolCalls.Writer.TryComplete();
                    subscriber.ProviderProgress.Complete();
                    subscriber.ToolProgress.Complete();
                    _liveToolCalls.Leave(subscriber.LiveToolCalls);
                    subscriber.DurableStateChanges.Writer.TryComplete();
                }
                _subscribers.Clear();
                _runId = null;
                _text.Clear();
                _reasoningText.Clear();
                _toolCallStarts.Clear();
                _providerProgress = null;
                _toolProgress = null;
                _textBytes = 0;
                _reasoningTextBytes = 0;
            }
        }

        private sealed class Subscriber(
            Channel<DeltaEvent> channel,
            Channel<ToolCallStartedEvent> toolCalls,
            LatestEventStream<ProviderProgressEvent> providerProgress,
            LatestEventStream<ToolProgressEvent> toolProgress,
            LiveToolCalls.Viewer liveToolCalls,
            Channel<bool> durableStateChanges,
            bool trackDurableToolChanges)
        {
            internal Channel<DeltaEvent> Channel { get; } = channel;
            internal Channel<ToolCallStartedEvent> ToolCalls { get; } = toolCalls;
            internal LatestEventStream<ProviderProgressEvent> ProviderProgress { get; } = providerProgress;
            internal LatestEventStream<ToolProgressEvent> ToolProgress { get; } = toolProgress;
            internal LiveToolCalls.Viewer LiveToolCalls { get; } = liveToolCalls;
            internal Channel<bool> DurableStateChanges { get; } = durableStateChanges;
            private HashSet<Guid>? _changedTools;
            private bool _unclassifiedChange;

            internal void RecordDurableChange(Guid? toolExecutionId)
            {
                if (!trackDurableToolChanges || _unclassifiedChange) return;
                if (toolExecutionId is { } id)
                {
                    var tools = _changedTools ??= [];
                    tools.Add(id);
                    if (tools.Count <= SubscriberCapacity) return;
                }

                _unclassifiedChange = true;
                _changedTools = null;
            }

            internal Guid[]? TakeChangedTools()
            {
                var result = _unclassifiedChange ? null : _changedTools?.ToArray() ?? [];
                _unclassifiedChange = false;
                _changedTools = null;
                return result;
            }
            internal bool Dropped;
        }
    }

    internal readonly record struct ConversationKey(Guid OwnerUserId, Guid ConversationId);
}
