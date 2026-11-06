using Npgsql;

/// <summary>
/// A conversation rewind that has not yet hidden the transcript: a files-and-conversation rewind
/// pending until the next admission, or an edited turn's rewind applied by its own admission.
/// <see cref="TargetRunId"/> is the run the conversation rewinds to; when
/// <see cref="VisibleThroughRunSequence"/> is set the target run stays visible only through that
/// <c>run_sequence</c> (a tool-group boundary), otherwise it stays visible whole. With
/// <see cref="HidesTarget"/> (edit and resend) the target run is hidden too: the conversation
/// returns to just before that turn's user message, and no visible-through point is allowed.
/// <see cref="Supersede"/> marks a voice supersede (<see cref="ChannelVoiceCoalescing"/>): the target
/// is the conversation's latest run, hidden alone; see <see cref="TranscriptVisibility.ApplyAsync"/>
/// for what such a rewind leaves untouched.
/// </summary>
internal sealed record PendingConversationRewind(Guid RewindId, Guid TargetRunId, int? VisibleThroughRunSequence,
    bool HidesTarget = false, bool Supersede = false);

/// <summary>
/// Source of pending files-and-conversation rewinds (owned by the projects slice, table
/// <c>coding_rewinds</c>). Contract for implementations: both methods run inside the caller's
/// transaction while it holds the conversation row lock (<c>FOR UPDATE</c>); rewind creation and
/// redo claim the conversation under that same lock (their git work runs after, while admission refuses
/// the claimed conversation as busy), so a rewind is either visible to an admission or created after it.
/// <see cref="FindPendingAsync"/> returns the conversation's single pending (not cancelled,
/// superseded or applied) rewind and locks its row, or null. <see cref="MarkAppliedAsync"/>
/// records that the admission of run <c>appliedRunId</c> applied it. Failures propagate.
/// </summary>
internal interface IPendingConversationRewindSource
{
    Task<PendingConversationRewind?> FindPendingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId,
        CancellationToken cancellationToken);

    Task MarkAppliedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid rewindId, Guid appliedRunId,
        CancellationToken cancellationToken);

    /// <summary>
    /// True while a rewind or redo claimed the conversation and is moving its files with no lock held
    /// (<see cref="CodingStore.ClaimGitOperationAsync"/>): an admission refuses the conversation as busy.
    /// </summary>
    Task<bool> HoldsGitOperationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId,
        CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>No coding rewinds exist: admission never hides transcript history.</summary>
internal sealed class NoPendingConversationRewindSource : IPendingConversationRewindSource
{
    internal static readonly NoPendingConversationRewindSource Instance = new();

    public Task<PendingConversationRewind?> FindPendingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId,
        CancellationToken cancellationToken) => Task.FromResult<PendingConversationRewind?>(null);

    public Task MarkAppliedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid rewindId, Guid appliedRunId,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No pending conversation rewind exists to mark applied.");
}
