internal sealed record ChannelVoiceCurrentParticipant(
    string NativeUserId, string? DisplayName, bool Muted, bool Deafened,
    bool ServerMuted, bool ServerDeafened, bool Reconnecting);

internal sealed record ChannelVoiceParticipantsSnapshot(
    Guid SessionId, string ScopeId, string ConversationId, DateTime JoinedAt,
    DateTime ObservedAt, IReadOnlyList<ChannelVoiceCurrentParticipant> Participants);
