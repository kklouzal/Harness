// Advisory and coalesced: terminal database state remains authoritative, and
// recovery keeps its durable poll even when no local notification is available.
internal sealed class ChannelVoiceOutboxWakeSignal(ChannelTransportWakeSignal? textOutbox = null) : CoalescingWakeSignal
{
    /// <summary>A run committed a message or its end: the voice outbox and the text outbox may both have something to send.</summary>
    internal void RunCommitted()
    {
        Signal();
        textOutbox?.Signal();
    }
}
