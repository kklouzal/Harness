using System.Collections.Concurrent;
using System.Threading.Channels;

internal sealed class AssistantDeltaBroadcaster : IDisposable
{
    internal const int MaxSubscribersPerConversation = 8;
    internal const int SubscriberCapacity = 32;
    internal const int MaxDeltaBytes = 65_536;

    private readonly ConcurrentDictionary<ConversationKey, Hub> _hubs = new();
    private int _disposed;

    internal bool Start(Guid ownerUserId, Guid conversationId, Guid runId)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        var key = new ConversationKey(ownerUserId, conversationId);
        var hub = _hubs.GetOrAdd(key, value => new Hub(this, value));
        return hub.Start(runId);
    }

    internal void Publish(Guid ownerUserId, Guid conversationId, Guid runId, string text)
        => Publish(ownerUserId, conversationId, runId, text, false);

    internal void PublishReasoning(Guid ownerUserId, Guid conversationId, Guid runId, string text)
        => Publish(ownerUserId, conversationId, runId, text, true);

    private void Publish(Guid ownerUserId, Guid conversationId, Guid runId, string text, bool reasoning)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxDeltaBytes)
            throw new InvalidOperationException($"Assistant delta exceeded the {MaxDeltaBytes}-byte fan-out limit.");
        if (_hubs.TryGetValue(new(ownerUserId, conversationId), out var hub)) hub.Publish(runId, text, reasoning);
    }

    internal Subscription? Subscribe(Guid ownerUserId, Guid conversationId)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        var key = new ConversationKey(ownerUserId, conversationId);
        var hub = _hubs.GetOrAdd(key, value => new Hub(this, value));
        var subscription = hub.Subscribe();
        if (subscription is null) RemoveIfIdle(key, hub);
        return subscription;
    }

    internal void Complete(Guid ownerUserId, Guid conversationId, Guid runId)
    {
        var key = new ConversationKey(ownerUserId, conversationId);
        if (_hubs.TryGetValue(key, out var hub))
        {
            hub.Complete(runId);
            RemoveIfIdle(key, hub);
        }
    }

    private void RemoveIfIdle(ConversationKey key, Hub hub)
    {
        if (hub.IsIdle) _hubs.TryRemove(new KeyValuePair<ConversationKey, Hub>(key, hub));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var pair in _hubs)
            if (_hubs.TryRemove(pair)) pair.Value.Dispose();
    }

    internal sealed record DeltaEvent(Guid ConversationId, Guid RunId, long Sequence, string? Text, bool Reset, bool Complete, bool Reasoning = false);

    internal sealed class Subscription : IDisposable
    {
        private readonly Hub _hub;
        private readonly Guid _id;
        private int _disposed;

        internal Subscription(Hub hub, Guid id, ChannelReader<DeltaEvent> reader)
        {
            _hub = hub;
            _id = id;
            Reader = reader;
        }

        internal ChannelReader<DeltaEvent> Reader { get; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _hub.Unsubscribe(_id);
        }
    }

    internal sealed class Hub(AssistantDeltaBroadcaster owner, ConversationKey key) : IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, Subscriber> _subscribers = [];
        private Guid? _runId;
        private long _sequence;
        private long _reasoningSequence;
        private bool _reasoningStarted;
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
                _reasoningStarted = false;
                Broadcast(new DeltaEvent(key.ConversationId, runId, 0, null, true, false));
                return true;
            }
        }

        internal Subscription? Subscribe()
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
                _subscribers.Add(id, new Subscriber(channel));
                if (_runId is Guid runId)
                {
                    channel.Writer.TryWrite(new DeltaEvent(key.ConversationId, runId, _sequence, null, true, false));
                    if (_reasoningStarted)
                        channel.Writer.TryWrite(new DeltaEvent(key.ConversationId, runId, _reasoningSequence, null, true, false, true));
                }
                return new Subscription(this, id, channel.Reader);
            }
        }

        internal void Publish(Guid runId, string text, bool reasoning)
        {
            lock (_gate)
            {
                if (_disposed || _runId != runId) return;
                if (reasoning && !_reasoningStarted)
                {
                    _reasoningStarted = true;
                    Broadcast(new DeltaEvent(key.ConversationId, runId, 0, null, true, false, true));
                }
                var sequence = reasoning ? ++_reasoningSequence : ++_sequence;
                var item = new DeltaEvent(key.ConversationId, runId, sequence, text, false, false, reasoning);
                foreach (var subscriber in _subscribers.Values)
                {
                    if (subscriber.Dropped)
                    {
                        ResetDroppedSubscriber(subscriber, runId);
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
                DeltaEvent? reasoningCompletion = _reasoningStarted
                    ? new DeltaEvent(key.ConversationId, runId, ++_reasoningSequence, null, true, true, true)
                    : null;
                var answerCompletion = new DeltaEvent(key.ConversationId, runId, ++_sequence, null, true, true);
                BroadcastCompletion(reasoningCompletion, answerCompletion);
                _runId = null;
                _sequence = 0;
                _reasoningSequence = 0;
                _reasoningStarted = false;
            }
        }

        private void Broadcast(DeltaEvent item)
        {
            foreach (var subscriber in _subscribers.Values)
                if (!subscriber.Channel.Writer.TryWrite(item)) subscriber.Dropped = true;
        }

        private void ResetDroppedSubscriber(Subscriber subscriber, Guid runId)
        {
            while (subscriber.Channel.Reader.TryRead(out _)) { }
            WriteReset(subscriber, new DeltaEvent(key.ConversationId, runId, _sequence, null, true, false));
            if (_reasoningStarted)
                WriteReset(subscriber, new DeltaEvent(key.ConversationId, runId, _reasoningSequence, null, true, false, true));
            subscriber.Dropped = false;
        }

        private void BroadcastCompletion(DeltaEvent? reasoningCompletion, DeltaEvent answerCompletion)
        {
            foreach (var subscriber in _subscribers.Values)
            {
                var reasoningDelivered = reasoningCompletion is null || subscriber.Channel.Writer.TryWrite(reasoningCompletion);
                if (subscriber.Dropped || !reasoningDelivered || !subscriber.Channel.Writer.TryWrite(answerCompletion))
                {
                    while (subscriber.Channel.Reader.TryRead(out _)) { }
                    if (reasoningCompletion is not null) WriteReset(subscriber, reasoningCompletion);
                    WriteReset(subscriber, answerCompletion);
                }
                subscriber.Dropped = false;
            }
        }

        private static void WriteReset(Subscriber subscriber, DeltaEvent item)
        {
            if (!subscriber.Channel.Writer.TryWrite(item))
                throw new InvalidOperationException("Could not deliver the assistant stream reset.");
        }

        internal void Unsubscribe(Guid id)
        {
            lock (_gate)
            {
                if (_subscribers.Remove(id, out var subscriber)) subscriber.Channel.Writer.TryComplete();
            }
            owner.RemoveIfIdle(key, this);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var subscriber in _subscribers.Values) subscriber.Channel.Writer.TryComplete();
                _subscribers.Clear();
                _runId = null;
            }
        }

        private sealed class Subscriber(Channel<DeltaEvent> channel)
        {
            internal Channel<DeltaEvent> Channel { get; } = channel;
            internal bool Dropped;
        }
    }

    internal readonly record struct ConversationKey(Guid OwnerUserId, Guid ConversationId);
}
