using System.Text.Json;

internal sealed record RuntimeIdentity(Guid InstanceId, DateTimeOffset StartedAt)
{
    internal static readonly RuntimeIdentity Current = new(Guid.NewGuid(), DateTimeOffset.UtcNow);
}

internal sealed record RuntimeLifecycleEvent(
    Guid Id, long Sequence, Guid AgentId, Guid ConversationId,
    string Session, string Reason, DateTimeOffset OccurredAt);

internal sealed record RuntimeLifecycleSnapshot(
    RuntimeIdentity Runtime, long DroppedOldest, RuntimeLifecycleEvent[] Events);

// Small transport journal, not a second durable event system. The server copies
// entries into the existing conversation wake queue before acknowledging them.
internal sealed class RuntimeLifecycleJournal
{
    internal const int Capacity = 256;
    private readonly object gate = new();
    private readonly Queue<RuntimeLifecycleEvent> events = new();
    private long sequence;
    private long dropped;

    internal void Add(PlaywrightSessionClosed closed)
    {
        lock (gate)
        {
            if (events.Count == Capacity) { events.Dequeue(); dropped++; }
            events.Enqueue(new(Guid.NewGuid(), ++sequence, closed.AgentId,
                closed.ConversationId, closed.Session, closed.Reason, closed.OccurredAt));
        }
    }

    internal RuntimeLifecycleSnapshot Read()
    {
        lock (gate) return new(RuntimeIdentity.Current, dropped, events.ToArray());
    }

    internal void Acknowledge(Guid instanceId, long through)
    {
        if (instanceId != RuntimeIdentity.Current.InstanceId || through < 0)
            throw new ArgumentException("Runtime acknowledgement does not match this instance.");
        lock (gate)
        {
            if (through > sequence) throw new ArgumentException("Runtime acknowledgement exceeds the journal.");
            while (events.TryPeek(out var item) && item.Sequence <= through) events.Dequeue();
        }
    }

    internal static string Content(RuntimeLifecycleEvent item) =>
        $"[Harness browser session closed]\nSession: {JsonSerializer.Serialize(item.Session)}\n" +
        $"Reason: {item.Reason}\nOccurred at: {item.OccurredAt:O}\n" +
        "The live session is unavailable. Explicitly reopen it or state_load a saved state if needed; no actions were replayed.";
}

internal sealed record RuntimeLifecycleAcknowledgement(Guid InstanceId, long Through);
