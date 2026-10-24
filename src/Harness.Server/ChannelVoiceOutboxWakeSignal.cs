// Advisory and coalesced: terminal database state remains authoritative, and
// recovery keeps its durable poll even when no local notification is available.
internal sealed class ChannelVoiceOutboxWakeSignal : CoalescingWakeSignal;
