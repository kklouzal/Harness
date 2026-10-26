using Npgsql;

/// <summary>
/// A user's "files and conversation" rewind that is waiting for the conversation's next admitted
/// turn (PHASE2-DESIGN D1.9). The files were already restored when the rewind was requested; the
/// transcript is masked only when the next turn is admitted, so redo stays possible until then.
/// <see cref="TargetRunId"/> is the run that produced the rewind's checkpoint. Messages of that run
/// with <c>run_sequence</c> at most <see cref="VisibleThroughRunSequence"/> stay visible (a tool-group
/// checkpoint); null keeps the whole target run visible (a turn checkpoint). Every later run of the
/// conversation is hidden.
/// </summary>
internal sealed record PendingConversationRewind(Guid RewindId, Guid TargetRunId, int? VisibleThroughRunSequence);

/// <summary>
/// Pending conversation rewinds, owned by the coding projects store (<c>coding_rewinds</c>) and
/// consumed by turn admission, which applies the transcript mask. Both members run inside the
/// caller's admission transaction:
/// <see cref="FindPendingAsync"/> returns the conversation's newest pending files-and-conversation
/// rewind and locks its row (<c>FOR UPDATE</c>), so a concurrent redo or newer rewind waits for the
/// admission to commit or roll back; null when none is pending. <see cref="MarkAppliedAsync"/> marks
/// exactly that row applied by the admitted run, in the same transaction; it throws when the row is
/// no longer pending (the admission must then roll back rather than mask without a record).
/// Failures propagate; neither member retries or swallows errors.
/// </summary>
internal interface IPendingConversationRewindSource
{
    Task<PendingConversationRewind?> FindPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CancellationToken cancellationToken);

    Task MarkAppliedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid rewindId,
        Guid appliedRunId, CancellationToken cancellationToken);
}
