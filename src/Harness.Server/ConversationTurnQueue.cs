using Npgsql;

/// <summary>A message waiting in a conversation's queue, as the live state and the queue routes show it.</summary>
internal sealed record QueuedTurnView(
    Guid Id, string RequestId, Guid RunId, string Content, IReadOnlyList<AttachmentMetadata> Attachments, DateTime CreatedAt,
    IReadOnlyList<MessageSkillChip> Skills, string QueueVersion);

internal enum TurnQueueStatus
{
    // Held behind the conversation's active run, or in a queue that is held (Entry).
    Queued,
    // The answer to a question, accepted while a run works: the run gets it, or the turn after it (AnswerAsync).
    Answered,
    // No run was active (or the request already is a turn): admitted like POST /turns (Admission).
    Turn,
    // Turn admission refused it (Admission), exactly as POST /turns would have.
    AdmissionRefused,
    // The active run is not one an ordinary turn can simply follow (a scheduled occurrence, another isolated context).
    NotQueueable,
    Full,
    ContentConflict,
    AttachmentConflict,
    SkillConflict,
    // The request ID already names steering of the active run.
    SteeringConflict,
    // The entry is no longer waiting: it was sent, steered or deleted.
    Gone,
    // Another tab changed what the user saw before requesting this action.
    Changed,
    // The queue moved to another run on every attempt.
    Busy,
    InvalidContent
}

internal sealed record TurnQueueOutcome(
    TurnQueueStatus Status,
    QueuedTurnView? Entry = null,
    ConversationTurnAdmissionOutcome? Admission = null,
    // Delete: the staged files the entry held; they are staged files of the conversation again.
    IReadOnlyList<Guid>? ReleasedAttachmentIds = null);

/// <summary>
/// The conversation's server-side message queue: a message sent while a run is active is kept (a pending
/// <c>queued</c> row of <see cref="RunSteeringStore"/>, attached to that run) and becomes a turn of its own when the
/// run ends, in the commit of that transition (<c>promote_pending_run_steering()</c>), whether or not any client is
/// connected. With no run active and nothing waiting the message is admitted at once. An open question does not hold the
/// queue: no message ends a question, so a queued message is an ordinary turn (<see cref="RunSteeringStore.QueueSchemaSql"/>).
/// The queue is held, on the run that ended, only after a run was stopped for a deletion that was then refused. The row lock
/// of the run an entry is attached to orders every change here with the transaction that sends it, so an entry is either
/// changed before it is sent or found gone, never both.
/// </summary>
internal sealed class ConversationTurnQueueService(
    IConfiguration configuration,
    ConversationTurnAdmissionService turnAdmission,
    RunSteeringCoordinator steeringCoordinator,
    AssistantDeltaBroadcaster broadcaster,
    UserNotificationBroadcaster notificationBroadcaster)
{
    /// <summary>
    /// Messages one conversation may hold; each is at most a turn's 20,000 characters and six files, so the bound caps
    /// what a conversation holds unsent at 400,000 characters. Only the web queues (a channel's messages are turns of
    /// their own), so the entries are what one person typed behind the work in progress: a handful in practice, and
    /// each becomes a whole later turn. Twenty is several times that and still a list a person can read and prune.
    /// The web treats a refusal at the bound as backpressure: the message waits in the tab and joins when a run's end
    /// has sent one of these (queuedTurnDispatch.ts), so nobody has to retry.
    /// </summary>
    internal const int MaxEntries = 20;
    internal const string AttachmentsOnlyContent = "Attached file(s) for review.";
    // Compare the reviewed row and its entire editable payload. The row can move to the next
    // run without a change to that payload. UUIDs have fixed width, UUID arrays have distinct
    // closing braces, and the message text comes last. Use this same expression on locked reads.
    internal const string QueueVersionSql =
        "encode(sha256(convert_to(s.id::text || s.attachment_ids::text || s.skill_ids::text || s.content, 'UTF8')), 'hex')";
    // A change that finds its run ended looks again: the entry moved to the next run or was sent.
    private const int Attempts = 4;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    private static readonly string StagedAttachmentSql = AttachmentProvenance.WebStaged.Replace("source_", "a.source_", StringComparison.Ordinal);

    private static TurnQueueOutcome SkillRefusal(UnavailableSkill[] unavailable) =>
        new(TurnQueueStatus.SkillConflict, Admission: new(ConversationTurnAdmissionStatus.SkillConflict, UnavailableSkills: unavailable));

    internal async Task<TurnQueueOutcome> EnqueueAsync(Guid ownerUserId, Guid conversationId, string content, string requestId,
        IReadOnlyList<Guid> attachmentIds, CancellationToken cancellationToken, IReadOnlyList<Guid>? skillIds = null)
    {
        var attachments = attachmentIds.ToArray();
        var skills = skillIds?.ToArray() ?? [];
        if (attachments.Length > AttachmentLimits.MaxFilesPerTurn || attachments.Any(id => id == Guid.Empty)
            || attachments.Distinct().Count() != attachments.Length)
            return new(TurnQueueStatus.AttachmentConflict);
        ConversationTurnAdmissionOutcome? admission = null;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken))
            {
                var connection = ownerDb.Connection;
                var transaction = ownerDb.Transaction;
                var (activeRun, ordinary, delegated) = await LockActiveRunAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
                if (activeRun is null && await LockHolderAsync(connection, transaction, ownerUserId, conversationId, cancellationToken) is { } holder)
                {
                    // A run began, or the held queue was sent, while the holder's lock was awaited: look again.
                    if (holder.Stale) continue;
                    (activeRun, ordinary) = (holder.RunId, true);
                }
                if (activeRun is { } runId)
                {
                    if (delegated) return new(TurnQueueStatus.AdmissionRefused, Admission: new(ConversationTurnAdmissionStatus.SubagentReadOnly));
                    if (ordinary) await AdoptWaitingAsync(connection, transaction, conversationId, runId, cancellationToken);
                    var outcome = await EnqueueBehindAsync(connection, transaction, ownerUserId, conversationId, runId, ordinary,
                        content, requestId, attachments, skills, cancellationToken);
                    if (outcome.Status == TurnQueueStatus.Queued)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
                    }
                    return outcome;
                }
                // Sent already: a queued message that became a turn answers a replay with that turn, whatever
                // happened to its files since (one removed before the run ended is not part of the turn).
                if (await PromotedTurnAsync(connection, transaction, ownerUserId, conversationId, requestId, content,
                        cancellationToken) is { } promoted)
                    return new(TurnQueueStatus.Turn, Admission: promoted);
            }
            admission = await turnAdmission.AdmitAsync(ownerUserId, conversationId, content, requestId, attachments, cancellationToken,
                skillIds: skills);
            // A run began between the two transactions: queue behind it.
            if (admission.Status != ConversationTurnAdmissionStatus.Busy) break;
        }
        // Every attempt found the held queue being sent (or a run beginning) under it.
        if (admission is null) return new(TurnQueueStatus.Busy);
        return admission.Status is ConversationTurnAdmissionStatus.Admitted or ConversationTurnAdmissionStatus.Replayed
            ? new(TurnQueueStatus.Turn, Admission: admission)
            : new(TurnQueueStatus.AdmissionRefused, Admission: admission);
    }

    /// <summary>
    /// The answer to an open question. With no run active it is admitted as the turn that answers it, whatever else is open or
    /// waits. While a run works it is accepted at once, and the question ends in that commit, so the answer can be neither
    /// refused nor lost: it is a pending steering row, which a run of a Harness-owned tool loop gets at its next tool-group
    /// boundary, and which otherwise forms the next turn, before every queued message (RunSteeringStore). A native agent gets
    /// it that way too: its own steering can end in stopping the run, which an answer must not cause.
    /// </summary>
    internal async Task<TurnQueueOutcome> AnswerAsync(Guid ownerUserId, Guid conversationId, string content, string requestId,
        Guid questionId, CancellationToken cancellationToken)
    {
        ConversationTurnAdmissionOutcome? admission = null;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken))
            {
                var connection = ownerDb.Connection;
                var transaction = ownerDb.Transaction;
                var (activeRun, ordinary, delegated) = await LockActiveRunAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
                if (await AnswerReplayAsync(connection, transaction, ownerUserId, conversationId, content, requestId, cancellationToken) is { } replay)
                    return replay;
                if (activeRun is { } runId)
                {
                    if (delegated) return new(TurnQueueStatus.AdmissionRefused, Admission: new(ConversationTurnAdmissionStatus.SubagentReadOnly));
                    var outcome = await AnswerDuringAsync(connection, transaction, ownerUserId, conversationId, runId, ordinary, content,
                        requestId, questionId, cancellationToken);
                    if (outcome.Status == TurnQueueStatus.Answered)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
                        notificationBroadcaster.NotifyAttentionChanged(ownerUserId);
                        steeringCoordinator.NotifyMessageAccepted(runId);
                    }
                    return outcome;
                }
            }
            admission = await turnAdmission.AdmitAsync(ownerUserId, conversationId, content, requestId, [], cancellationToken, questionId);
            // A run began between the two transactions: it gets the answer.
            if (admission.Status != ConversationTurnAdmissionStatus.Busy) break;
        }
        return admission!.Status is ConversationTurnAdmissionStatus.Admitted or ConversationTurnAdmissionStatus.Replayed
            ? new(TurnQueueStatus.Turn, Admission: admission)
            : new(TurnQueueStatus.AdmissionRefused, Admission: admission);
    }

    // The answer was accepted already: as a turn, or for a run that worked then, whether that run has it by now or not. The
    // question is gone since, so without this a repeated request would read as an answer to a question that is not open.
    private static async Task<TurnQueueOutcome?> AnswerReplayAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, string content, string requestId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT r.request_content_sha256 IS NOT DISTINCT FROM sha256(convert_to(@content, 'UTF8')), r.id AS run, m.id
            FROM runs r JOIN messages m ON m.run_id=r.id AND m.role='user' AND m.run_sequence=0
            WHERE r.conversation_id=@conversation AND r.owner_user_id=@owner AND r.request_id=@request
            UNION ALL
            SELECT s.content=@content, NULL, NULL FROM run_steering_requests s
            WHERE s.conversation_id=@conversation AND s.owner_user_id=@owner AND s.request_id=@request
            ORDER BY run NULLS LAST LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("request", requestId);
        command.Parameters.AddWithValue("content", content);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return !reader.GetBoolean(0) ? new(TurnQueueStatus.ContentConflict)
            : reader.IsDBNull(1) ? new(TurnQueueStatus.Answered)
            : new(TurnQueueStatus.Turn, Admission: new(ConversationTurnAdmissionStatus.Replayed, conversationId, reader.GetGuid(2), reader.GetGuid(1)));
    }

    private static async Task<TurnQueueOutcome> AnswerDuringAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, Guid runId, bool ordinary, string content, string requestId, Guid questionId, CancellationToken cancellationToken)
    {
        await using (var question = new NpgsqlCommand("""
            SELECT asking.execution_scope_id=working.execution_scope_id
            FROM pending_user_questions question
            JOIN runs asking ON asking.id=question.run_id
            JOIN runs working ON working.id=@run
            WHERE question.tool_execution_id=@question AND question.conversation_id=@conversation AND question.owner_user_id=@owner
            FOR UPDATE OF question;
            """, connection, transaction))
        {
            question.Parameters.AddWithValue("run", runId);
            question.Parameters.AddWithValue("question", questionId);
            question.Parameters.AddWithValue("conversation", conversationId);
            question.Parameters.AddWithValue("owner", ownerUserId);
            if (await question.ExecuteScalarAsync(cancellationToken) is not bool sameContext)
                return new(TurnQueueStatus.AdmissionRefused, Admission: new(ConversationTurnAdmissionStatus.StaleQuestion));
            // The run that works never knew of this question, or nothing of the ordinary conversation can follow it.
            if (!sameContext || !ordinary) return new(TurnQueueStatus.NotQueueable);
        }
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO run_steering_requests (id, owner_user_id, conversation_id, run_id, request_id, content, disposition, delivery_status)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, @request, @content, 'boundary', 'pending');
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("owner", ownerUserId);
            insert.Parameters.AddWithValue("conversation", conversationId);
            insert.Parameters.AddWithValue("run", runId);
            insert.Parameters.AddWithValue("request", requestId);
            insert.Parameters.AddWithValue("content", content);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await PendingUserQuestionStore.ClearAsync(connection, transaction, ownerUserId, conversationId, questionId, cancellationToken);
        return new(TurnQueueStatus.Answered);
    }

    // The conversation's active run under its row lock, whether an ordinary turn can follow it, and whether the conversation is a
    // subagent's. FOR UPDATE as steering takes it (RunSteeringService): a run that ends while this waits is no longer returned,
    // and the message is then admitted as a turn.
    private static async Task<(Guid? RunId, bool Ordinary, bool Delegated)> LockActiveRunAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var active = new NpgsqlCommand("""
            SELECT r.id,
                   NOT EXISTS (SELECT 1 FROM cron_job_runs WHERE run_id=r.id)
                   AND EXISTS (SELECT 1 FROM execution_scopes scope
                       WHERE scope.id=r.execution_scope_id AND scope.kind='ordinary'),
                   EXISTS (SELECT 1 FROM team_members WHERE conversation_id=r.conversation_id)
            FROM runs r
            WHERE r.conversation_id=@conversation AND r.owner_user_id=@owner AND r.status IN ('queued','running')
            FOR UPDATE OF r;
            """, connection, transaction);
        active.Parameters.AddWithValue("conversation", conversationId);
        active.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await active.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetBoolean(1), reader.GetBoolean(2)) : (null, false, false);
    }

    /// <summary>
    /// With no run active: the ended run whose queue is held (the newest waiting entry's), locked, which a message joins
    /// instead of becoming a turn. The transaction that sends a waiting queue on locks the run it waits on, so the message is
    /// in the queue before that happens or finds it moved (stale). Null: nothing holds a queue here, and the message is
    /// admitted as a turn.
    /// </summary>
    private static async Task<(Guid RunId, bool Stale)?> LockHolderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        Guid holder;
        await using (var find = new NpgsqlCommand("""
            SELECT s.run_id FROM run_steering_requests s
            WHERE s.conversation_id=@conversation AND s.owner_user_id=@owner
              AND s.disposition='queued' AND s.delivery_status='pending'
            ORDER BY s.created_at DESC, s.id DESC LIMIT 1;
            """, connection, transaction))
        {
            find.Parameters.AddWithValue("owner", ownerUserId);
            find.Parameters.AddWithValue("conversation", conversationId);
            if (await find.ExecuteScalarAsync(cancellationToken) is not Guid run) return null;
            holder = run;
        }
        // Two statements: the check must see what the transaction that held the lock committed, and a statement that
        // waited for the lock would still read as of its own start.
        await using var hold = new NpgsqlCommand("""
            SELECT 1 FROM runs WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation FOR UPDATE;
            SELECT NOT EXISTS (SELECT 1 FROM runs active WHERE active.conversation_id=@conversation AND active.status IN ('queued','running'))
               AND EXISTS (SELECT 1 FROM run_steering_requests s
                        WHERE s.run_id=@run AND s.disposition='queued' AND s.delivery_status='pending')
            WHERE EXISTS (SELECT 1 FROM runs r WHERE r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=@conversation);
            """, connection, transaction);
        hold.Parameters.AddWithValue("run", holder);
        hold.Parameters.AddWithValue("owner", ownerUserId);
        hold.Parameters.AddWithValue("conversation", conversationId);
        await using var state = await hold.ExecuteReaderAsync(cancellationToken);
        await state.NextResultAsync(cancellationToken);
        return (holder, !(await state.ReadAsync(cancellationToken) && state.GetBoolean(0)));
    }

    /// <summary>
    /// Under the active run's row lock: entries that still wait on an ended run (a queue that was held when this run
    /// began outside the transactions that move it) join this run, so the conversation's queue is one list, in order,
    /// that this run's end sends and that steering finds. Only for a run an ordinary turn can follow.
    /// </summary>
    internal static async Task AdoptWaitingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId,
        Guid runId, CancellationToken cancellationToken)
    {
        await using var adopt = new NpgsqlCommand("""
            UPDATE run_steering_requests waiting SET run_id=@run
            WHERE waiting.conversation_id=@conversation AND waiting.disposition='queued' AND waiting.delivery_status='pending'
              AND waiting.run_id<>@run
              AND NOT EXISTS (SELECT 1 FROM run_steering_requests taken
                  WHERE taken.run_id=@run AND taken.request_id=waiting.request_id);
            """, connection, transaction);
        adopt.Parameters.AddWithValue("conversation", conversationId);
        adopt.Parameters.AddWithValue("run", runId);
        await adopt.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<TurnQueueOutcome> EnqueueBehindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, Guid runId, bool ordinary, string content, string requestId, Guid[] attachments,
        Guid[] skills, CancellationToken cancellationToken)
    {
        // This request, already accepted for this run.
        Guid? existing = null;
        string? disposition = null;
        var same = false;
        await using (var replay = new NpgsqlCommand("""
            SELECT id, disposition, content=@content AND attachment_ids=@attachments AND skill_ids=@skills
            FROM run_steering_requests WHERE run_id=@run AND request_id=@request;
            """, connection, transaction))
        {
            replay.Parameters.AddWithValue("skills", skills);
            replay.Parameters.AddWithValue("run", runId);
            replay.Parameters.AddWithValue("request", requestId);
            replay.Parameters.AddWithValue("content", content);
            replay.Parameters.AddWithValue("attachments", attachments);
            await using var reader = await replay.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                existing = reader.GetGuid(0);
                disposition = reader.GetString(1);
                same = reader.GetBoolean(2);
            }
        }
        switch (disposition)
        {
            case "queued":
                return same
                    ? new(TurnQueueStatus.Queued, await ReadEntryAsync(connection, transaction, ownerUserId, conversationId, existing!.Value, cancellationToken))
                    : new(TurnQueueStatus.ContentConflict);
            // Steering that fell back to stopping the run: the message it carried is sent as the next turn.
            case "restart" when same:
                await using (var requeue = new NpgsqlCommand("""
                    UPDATE run_steering_requests SET disposition='queued', delivery_status='pending', delivered_at=NULL
                    WHERE id=@id AND disposition='restart';
                    """, connection, transaction))
                {
                    requeue.Parameters.AddWithValue("id", existing!.Value);
                    await requeue.ExecuteNonQueryAsync(cancellationToken);
                }
                return new(TurnQueueStatus.Queued, await ReadEntryAsync(connection, transaction, ownerUserId, conversationId, existing.Value, cancellationToken));
            case "restart":
                return new(TurnQueueStatus.ContentConflict);
            case not null:
                return new(TurnQueueStatus.SteeringConflict);
        }
        // This request, already a turn of the conversation (the active one, or an earlier one).
        await using (var turn = new NpgsqlCommand("""
            SELECT r.id, m.id, r.request_content_sha256 IS NOT DISTINCT FROM sha256(convert_to(@content, 'UTF8'))
            FROM runs r JOIN messages m ON m.run_id=r.id AND m.role='user' AND m.run_sequence=0
            WHERE r.conversation_id=@conversation AND r.owner_user_id=@owner AND r.request_id=@request;
            """, connection, transaction))
        {
            turn.Parameters.AddWithValue("conversation", conversationId);
            turn.Parameters.AddWithValue("owner", ownerUserId);
            turn.Parameters.AddWithValue("request", requestId);
            turn.Parameters.AddWithValue("content", content);
            await using var reader = await turn.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                return reader.GetBoolean(2)
                    ? new(TurnQueueStatus.Turn, Admission: new(ConversationTurnAdmissionStatus.Replayed, conversationId, reader.GetGuid(1), reader.GetGuid(0)))
                    : new(TurnQueueStatus.ContentConflict);
        }
        // The promoted turn continues the ended run's context, which must be the one an ordinary turn continues.
        if (!ordinary) return new(TurnQueueStatus.NotQueueable);
        await using (var count = new NpgsqlCommand("""
            SELECT count(*) FROM run_steering_requests
            WHERE conversation_id=@conversation AND disposition='queued' AND delivery_status='pending';
            """, connection, transaction))
        {
            count.Parameters.AddWithValue("conversation", conversationId);
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= MaxEntries) return new(TurnQueueStatus.Full);
        }
        if (!await AttachmentsAvailableAsync(connection, transaction, ownerUserId, conversationId, attachments, null, cancellationToken))
            return new(TurnQueueStatus.AttachmentConflict);
        if (await SkillStore.UnattachableAsync(connection, transaction, ownerUserId, skills, cancellationToken) is { } unavailable)
            return SkillRefusal(unavailable);
        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO run_steering_requests (id, owner_user_id, conversation_id, run_id, request_id, content,
                disposition, delivery_status, attachment_ids, skill_ids)
            VALUES (@id, @owner, @conversation, @run, @request, @content, 'queued', 'pending', @attachments, @skills);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("skills", skills);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", ownerUserId);
            insert.Parameters.AddWithValue("conversation", conversationId);
            insert.Parameters.AddWithValue("run", runId);
            insert.Parameters.AddWithValue("request", requestId);
            insert.Parameters.AddWithValue("content", content);
            insert.Parameters.AddWithValue("attachments", attachments);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        return new(TurnQueueStatus.Queued, await ReadEntryAsync(connection, transaction, ownerUserId, conversationId, id, cancellationToken));
    }

    /// <summary>
    /// Replaces a waiting entry's text (and, when <paramref name="attachmentIds"/> is given, its files) in place:
    /// its position and request ID stay. Empty text is allowed only for an entry that holds files.
    /// </summary>
    internal Task<TurnQueueOutcome> EditAsync(Guid ownerUserId, Guid conversationId, Guid entryId, string? content,
        IReadOnlyList<Guid>? attachmentIds, CancellationToken cancellationToken, IReadOnlyList<Guid>? skillIds = null,
        string? expectedQueueVersion = null)
    {
        var attachments = attachmentIds?.ToArray();
        var skills = skillIds?.ToArray();
        if (attachments is not null && (attachments.Length > AttachmentLimits.MaxFilesPerTurn || attachments.Any(id => id == Guid.Empty)
            || attachments.Distinct().Count() != attachments.Length))
            return Task.FromResult(new TurnQueueOutcome(TurnQueueStatus.AttachmentConflict));
        return ChangeAsync(ownerUserId, conversationId, entryId, expectedQueueVersion, async (connection, transaction, runId) =>
        {
            if (attachments is not null && !await AttachmentsAvailableAsync(connection, transaction, ownerUserId, conversationId,
                    attachments, entryId, cancellationToken))
                return new(TurnQueueStatus.AttachmentConflict);
            if (skills is not null && await SkillStore.UnattachableAsync(connection, transaction, ownerUserId, skills, cancellationToken) is { } unavailable)
                return SkillRefusal(unavailable);
            await using var update = new NpgsqlCommand("""
                UPDATE run_steering_requests
                SET content=CASE WHEN @blank THEN @files_only ELSE @content END,
                    attachment_ids=COALESCE(@attachments, attachment_ids), skill_ids=COALESCE(@skills, skill_ids)
                WHERE id=@id AND run_id=@run AND disposition='queued' AND delivery_status='pending'
                  AND (NOT @blank OR cardinality(COALESCE(@attachments, attachment_ids))>0);
                """, connection, transaction);
            update.Parameters.AddWithValue("id", entryId);
            update.Parameters.AddWithValue("run", runId);
            update.Parameters.AddWithValue("content", content ?? "");
            update.Parameters.AddWithValue("blank", string.IsNullOrWhiteSpace(content));
            update.Parameters.AddWithValue("files_only", AttachmentsOnlyContent);
            update.Parameters.Add("attachments", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid).Value =
                (object?)attachments ?? DBNull.Value;
            update.Parameters.Add("skills", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid).Value =
                (object?)skills ?? DBNull.Value;
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                // Under the run lock the entry is still waiting, so only the text rule refused it.
                return new(TurnQueueStatus.InvalidContent);
            return new(TurnQueueStatus.Queued,
                await ReadEntryAsync(connection, transaction, ownerUserId, conversationId, entryId, cancellationToken));
        }, cancellationToken);
    }

    /// <summary>Removes a waiting entry. Its staged files stay staged in the conversation; the caller removes them.</summary>
    internal Task<TurnQueueOutcome> DeleteAsync(Guid ownerUserId, Guid conversationId, Guid entryId,
        CancellationToken cancellationToken, string? expectedQueueVersion = null) =>
        ChangeAsync(ownerUserId, conversationId, entryId, expectedQueueVersion, async (connection, transaction, runId) =>
        {
            await using var delete = new NpgsqlCommand("""
                DELETE FROM run_steering_requests
                WHERE id=@id AND run_id=@run AND disposition='queued' AND delivery_status='pending'
                RETURNING attachment_ids;
                """, connection, transaction);
            delete.Parameters.AddWithValue("id", entryId);
            delete.Parameters.AddWithValue("run", runId);
            return await delete.ExecuteScalarAsync(cancellationToken) is Guid[] released
                ? new(TurnQueueStatus.Queued, ReleasedAttachmentIds: released)
                : new TurnQueueOutcome(TurnQueueStatus.Gone);
        }, cancellationToken);

    /// <summary>
    /// Takes back a message given with Steer that the agent has not got yet (RunSteeringStore): it is a queued message again, at
    /// the place it was accepted at. Gone once it was delivered, or its run ended and it became the next turn.
    /// </summary>
    internal Task<TurnQueueOutcome> TakeBackAsync(Guid ownerUserId, Guid conversationId, Guid entryId, CancellationToken cancellationToken) =>
        ChangeAsync(ownerUserId, conversationId, entryId, null, async (connection, transaction, runId) =>
        {
            await using var requeue = new NpgsqlCommand("UPDATE run_steering_requests SET disposition='queued' WHERE id=@id AND run_id=@run",
                connection, transaction);
            requeue.Parameters.AddWithValue("id", entryId);
            requeue.Parameters.AddWithValue("run", runId);
            await requeue.ExecuteNonQueryAsync(cancellationToken);
            return new(TurnQueueStatus.Queued,
                await ReadEntryAsync(connection, transaction, ownerUserId, conversationId, entryId, cancellationToken));
        }, cancellationToken, waitingAs: "boundary");

    /// <summary>
    /// For the deletion of a conversation that has messages waiting (DELETE /api/conversations/{id}?discardQueue=true):
    /// stops its active run and keeps everything pending behind it unsent, in one commit under the run's row lock
    /// (<see cref="RunSteeringStore.HoldSetting"/>), so that run's end sends nothing and the conversation is idle.
    /// Nothing is discarded here: the deletion's own commit takes the queue with the conversation, and a deletion that
    /// is then refused leaves every message waiting (listed as held, <see cref="ReadHoldAsync"/>), for the retry or for
    /// the person. Steering not yet delivered joins the queue, so it is listed and removable like the rest. False,
    /// with nothing changed, when no run is active or no message is queued: an active run alone refuses deletion.
    /// </summary>
    internal async Task<bool> StopAndHoldAsync(Guid ownerUserId, Guid conversationId,
        RunCancellationCoordinator cancellationCoordinator, CancellationToken cancellationToken)
    {
        Guid runId;
        RunCancellationMutation cancellation;
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken))
        {
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            await using (var hold = new NpgsqlCommand("""
                SELECT id FROM runs
                WHERE conversation_id=@conversation AND owner_user_id=@owner AND status IN ('queued','running')
                FOR UPDATE;
                """, connection, transaction))
            {
                hold.Parameters.AddWithValue("conversation", conversationId);
                hold.Parameters.AddWithValue("owner", ownerUserId);
                if (await hold.ExecuteScalarAsync(cancellationToken) is not Guid active) return false;
                runId = active;
            }
            // Under the lock: rows still pending on this run are exactly what its end would send.
            await using (var keep = new NpgsqlCommand($"""
                WITH held AS (
                    UPDATE run_steering_requests SET disposition='queued'
                    WHERE run_id=@run AND delivery_status='pending' AND disposition='boundary'
                      AND EXISTS (SELECT 1 FROM run_steering_requests waiting
                          WHERE waiting.conversation_id=@conversation AND waiting.disposition='queued'
                            AND waiting.delivery_status='pending')
                    RETURNING 1)
                SELECT EXISTS (SELECT 1 FROM run_steering_requests waiting
                        WHERE waiting.conversation_id=@conversation AND waiting.disposition='queued'
                          AND waiting.delivery_status='pending'),
                    (SELECT count(*) FROM held), set_config('{RunSteeringStore.HoldSetting}', 'on', true);
                """, connection, transaction))
            {
                keep.Parameters.AddWithValue("run", runId);
                keep.Parameters.AddWithValue("conversation", conversationId);
                if (await keep.ExecuteScalarAsync(cancellationToken) is not true) return false;
            }
            // The user's Stop, as POST /api/runs/{id}/cancel records it.
            if (await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction, ownerUserId, runId,
                    cancellationToken, suppressAutonomousWakes: true) is not { } cancelled)
                return false;
            cancellation = cancelled;
            await SubagentStore.MarkUserStoppedAsync(connection, transaction, ownerUserId, runId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        if (cancellation.StartedAt is not null) cancellationCoordinator.Cancel(runId);
        broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        broadcaster.Complete(ownerUserId, conversationId, runId);
        return true;
    }

    // Runs a change of one waiting entry under its run's row lock, whether that run is working or ended with its queue
    // held. The transaction that sends the entry or moves it to another run holds that lock (and the entry's) until
    // its commit: the change then finds it gone or looks again.
    private async Task<TurnQueueOutcome> ChangeAsync(Guid ownerUserId, Guid conversationId, Guid entryId, string? expectedQueueVersion,
        Func<NpgsqlConnection, NpgsqlTransaction, Guid, Task<TurnQueueOutcome>> change, CancellationToken cancellationToken,
        string waitingAs = "queued")
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            Guid runId;
            await using (var find = new NpgsqlCommand("""
                SELECT run_id FROM run_steering_requests
                WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation
                  AND disposition=@waiting_as AND delivery_status='pending';
                """, connection, transaction))
            {
                find.Parameters.AddWithValue("waiting_as", waitingAs);
                find.Parameters.AddWithValue("id", entryId);
                find.Parameters.AddWithValue("owner", ownerUserId);
                find.Parameters.AddWithValue("conversation", conversationId);
                if (await find.ExecuteScalarAsync(cancellationToken) is not Guid run) return new(TurnQueueStatus.Gone);
                runId = run;
            }
            await using (var hold = new NpgsqlCommand("SELECT 1 FROM runs WHERE id=@run FOR UPDATE", connection, transaction))
            {
                hold.Parameters.AddWithValue("run", runId);
                if (await hold.ExecuteScalarAsync(cancellationToken) is null) continue;
            }
            // The entry may have left this run while the lock was awaited (sent, steered, deleted, or moved to
            // another run): only a row still waiting on the locked run is changed.
            await using (var waiting = new NpgsqlCommand($"""
                SELECT @version IS NULL OR {QueueVersionSql}=@version FROM run_steering_requests s
                WHERE id=@id AND run_id=@run AND disposition=@waiting_as AND delivery_status='pending' FOR UPDATE;
                """, connection, transaction))
            {
                waiting.Parameters.AddWithValue("waiting_as", waitingAs);
                waiting.Parameters.AddWithValue("id", entryId);
                waiting.Parameters.AddWithValue("run", runId);
                waiting.Parameters.Add("version", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)expectedQueueVersion ?? DBNull.Value;
                if (await waiting.ExecuteScalarAsync(cancellationToken) is not bool matches) continue;
                if (!matches) return new(TurnQueueStatus.Changed);
            }
            var outcome = await change(connection, transaction, runId);
            if (outcome.Status == TurnQueueStatus.Queued)
            {
                await transaction.CommitAsync(cancellationToken);
                broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
            }
            return outcome;
        }
        return new(TurnQueueStatus.Busy);
    }

    // The files exist, are staged in this conversation's composer, fit one turn and belong to no other waiting entry.
    private static async Task<bool> AttachmentsAvailableAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, Guid[] attachments, Guid? exceptEntry, CancellationToken cancellationToken)
    {
        if (attachments.Length == 0) return true;
        await using (var staged = new NpgsqlCommand($"""
            SELECT byte_length FROM message_attachments
            WHERE owner_user_id=@owner AND conversation_id=@conversation AND message_id IS NULL
              AND {AttachmentProvenance.WebStaged} AND id = ANY(@attachments)
            FOR UPDATE;
            """, connection, transaction))
        {
            staged.Parameters.AddWithValue("owner", ownerUserId);
            staged.Parameters.AddWithValue("conversation", conversationId);
            staged.Parameters.AddWithValue("attachments", attachments);
            await using var reader = await staged.ExecuteReaderAsync(cancellationToken);
            var found = 0;
            long bytes = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                found++;
                bytes = checked(bytes + reader.GetInt64(0));
            }
            if (found != attachments.Length || bytes > AttachmentLimits.MaxTurnBytes) return false;
        }
        await using var claimed = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM run_steering_requests
                WHERE conversation_id=@conversation AND owner_user_id=@owner AND disposition='queued'
                  AND delivery_status='pending' AND attachment_ids && @attachments AND id IS DISTINCT FROM @except);
            """, connection, transaction);
        claimed.Parameters.AddWithValue("conversation", conversationId);
        claimed.Parameters.AddWithValue("owner", ownerUserId);
        claimed.Parameters.AddWithValue("attachments", attachments);
        claimed.Parameters.Add("except", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)exceptEntry ?? DBNull.Value;
        return !(bool)(await claimed.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<ConversationTurnAdmissionOutcome?> PromotedTurnAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid ownerUserId, Guid conversationId, string requestId, string content,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT r.id, m.id
            FROM run_steering_requests s
            JOIN runs r ON r.id=s.promoted_run_id AND r.request_id=s.request_id
            JOIN messages m ON m.run_id=r.id AND m.role='user' AND m.run_sequence=0
            WHERE s.conversation_id=@conversation AND s.owner_user_id=@owner AND s.request_id=@request
              AND s.disposition='next_turn' AND s.content=@content
              AND r.request_content_sha256 IS NOT DISTINCT FROM sha256(convert_to(@content, 'UTF8'))
            LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("request", requestId);
        command.Parameters.AddWithValue("content", content);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(ConversationTurnAdmissionStatus.Replayed, conversationId, reader.GetGuid(1), reader.GetGuid(0))
            : null;
    }

    private static async Task<QueuedTurnView> ReadEntryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, Guid entryId, CancellationToken cancellationToken) =>
        (await ReadAsync(connection, transaction, ownerUserId, conversationId, entryId, cancellationToken)).Single();

    /// <summary>The conversation's waiting messages in the order they will be sent; empty when none waits. An entry
    /// whose run has ended is here only while the queue is held (<see cref="ReadHoldAsync"/>): otherwise that
    /// transition's commit sent it or moved it to the next run.</summary>
    internal static async Task<IReadOnlyList<QueuedTurnView>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, Guid? entryId, CancellationToken cancellationToken)
    {
        // The second statement lists the staged files each entry still holds, in the entry's order.
        const string from = "FROM run_steering_requests s";
        const string where = """
            WHERE s.conversation_id=@conversation AND s.owner_user_id=@owner
              AND s.disposition='queued' AND s.delivery_status='pending' AND (@entry IS NULL OR s.id=@entry)
            """;
        await using var command = new NpgsqlCommand($"""
            SELECT s.id, s.request_id, s.run_id, s.content, s.created_at, {QueueVersionSql} {from} {where} ORDER BY s.created_at, s.id;
            SELECT s.id, a.id, a.original_file_name, a.kind, a.media_type, a.byte_length,
                   encode(a.sha256, 'hex'), a.workspace_relative_path, a.created_at, a.source_tool_execution_id
            {from}
            CROSS JOIN LATERAL unnest(s.attachment_ids) WITH ORDINALITY listed(id, position)
            JOIN message_attachments a ON a.id=listed.id AND a.owner_user_id=s.owner_user_id
                AND a.conversation_id=s.conversation_id AND a.message_id IS NULL AND {StagedAttachmentSql}
            {where}
            ORDER BY s.id, listed.position;
            {MessageSkillChips.QueuedSql(from, where)}
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.Add("entry", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)entryId ?? DBNull.Value;
        var rows = new List<(Guid Id, string RequestId, Guid RunId, string Content, DateTime CreatedAt, string QueueVersion)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3), reader.GetDateTime(4), reader.GetString(5)));
        if (rows.Count == 0) return [];
        await reader.NextResultAsync(cancellationToken);
        var attachments = await AttachmentMetadata.ReadByMessageAsync(reader, cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        var skills = await MessageSkillChips.ReadAsync(reader, cancellationToken);
        return rows.Select(row => new QueuedTurnView(row.Id, row.RequestId, row.RunId, row.Content,
            attachments.GetValueOrDefault(row.Id) ?? [], row.CreatedAt, skills.GetValueOrDefault(row.Id) ?? [], row.QueueVersion)).ToArray();
    }

    /// <summary>
    /// Why a conversation with waiting messages is not sending them although no run is working, for the live state:
    /// <c>stopped</c> (the run before them was stopped for a deletion that was then refused: they follow the next turn). Null
    /// while a run is working.
    /// </summary>
    internal static async Task<string?> ReadHoldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT CASE WHEN EXISTS (SELECT 1 FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner
                AND status IN ('queued','running')) THEN NULL ELSE 'stopped' END;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }
}

internal static class ConversationTurnQueueEndpoints
{
    internal sealed record EnqueueRequest(string? Content, string? RequestId, IReadOnlyList<Guid>? AttachmentIds,
        IReadOnlyList<Guid>? SkillIds = null, Guid? AnswerToQuestionId = null);

    // SkillIds, like AttachmentIds, replaces the entry's skills when given and keeps them when absent.
    internal sealed record EditRequest(string? Content, IReadOnlyList<Guid>? AttachmentIds, IReadOnlyList<Guid>? SkillIds = null);

    internal static void MapConversationTurnQueue(this WebApplication app)
    {
        app.MapPost("/api/conversations/{conversationId:guid}/queue", EnqueueAsync);
        app.MapPut("/api/conversations/{conversationId:guid}/queue/{entryId:guid}", EditAsync);
        app.MapDelete("/api/conversations/{conversationId:guid}/queue/{entryId:guid}", DeleteAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/steering/{entryId:guid}/take-back", TakeBackAsync);
    }

    private static async Task<IResult> TakeBackAsync(Guid conversationId, Guid entryId, CurrentIdentity identity,
        ConversationTurnQueueService queue, CancellationToken cancellationToken)
    {
        var outcome = await queue.TakeBackAsync(identity.User.Id, conversationId, entryId, cancellationToken);
        return outcome.Status switch
        {
            TurnQueueStatus.Queued => Results.Ok(outcome.Entry),
            TurnQueueStatus.Gone => Results.Conflict(new
            {
                error = "The agent already has this message, so it cannot be taken back.",
                code = "steering_delivered"
            }),
            _ => Failure(outcome)
        };
    }

    private static async Task<IResult> EnqueueAsync(Guid conversationId, EnqueueRequest request, IConfiguration configuration,
        CurrentIdentity identity, ConversationTurnQueueService queue, CancellationToken cancellationToken)
    {
        var attachmentIds = request.AttachmentIds?.ToArray() ?? [];
        var content = string.IsNullOrWhiteSpace(request.Content) && attachmentIds.Length > 0
            ? ConversationTurnQueueService.AttachmentsOnlyContent
            : request.Content;
        if (request.RequestId is null) return Results.BadRequest(new { error = "A queued message needs a request ID." });
        if (FeatureEndpoints.TurnRequestError(content, request.RequestId) is { } invalid)
            return Results.BadRequest(new { error = invalid });
        // An answer is text: the question's controls attach nothing.
        if (request.AnswerToQuestionId is not null && (attachmentIds.Length > 0 || request.SkillIds is { Count: > 0 }))
            return Results.BadRequest(new { error = "The answer to a question carries no files or skills." });
        var outcome = request.AnswerToQuestionId is { } questionId
            ? await queue.AnswerAsync(identity.User.Id, conversationId, content!, request.RequestId, questionId, cancellationToken)
            : await queue.EnqueueAsync(identity.User.Id, conversationId, content!, request.RequestId, attachmentIds,
                cancellationToken, request.SkillIds);
        return outcome.Status switch
        {
            TurnQueueStatus.Queued => Results.Json(new { disposition = "queued", entry = outcome.Entry },
                statusCode: StatusCodes.Status202Accepted),
            TurnQueueStatus.Answered => Results.Json(new { disposition = "answered" }, statusCode: StatusCodes.Status202Accepted),
            TurnQueueStatus.Turn => Results.Json(new
            {
                disposition = "turn",
                turn = await FeatureEndpoints.ReadAdmittedTurnAsync(configuration, identity.User.Id, outcome.Admission!, cancellationToken)
            }, statusCode: StatusCodes.Status202Accepted),
            TurnQueueStatus.AdmissionRefused => FeatureEndpoints.AdmissionFailure(outcome.Admission!)
                ?? throw new InvalidOperationException("A refused admission has no HTTP form."),
            TurnQueueStatus.NotQueueable => Results.Conflict(new
            {
                error = "The work that is running is not part of the ordinary conversation, so a message cannot be queued behind it. Send it when that work has finished.",
                code = "queue_unavailable"
            }),
            TurnQueueStatus.Full => Results.Conflict(new
            {
                error = $"This conversation already has {ConversationTurnQueueService.MaxEntries} queued messages. Wait for one to be sent, or delete one.",
                code = "queue_full"
            }),
            TurnQueueStatus.SteeringConflict => Results.Conflict(new
            {
                error = "This message was already sent to the active run as steering.",
                code = "request_conflict"
            }),
            _ => Failure(outcome)
        };
    }

    internal static IResult? VersionError(string? version) =>
        version is null || (version.Length == 64 && version.All(char.IsAsciiHexDigitLower))
            ? null : Results.BadRequest(new { error = "Expected the queue version from the message being changed." });

    private static async Task<IResult> EditAsync(Guid conversationId, Guid entryId, EditRequest request, string? expectedQueueVersion, CurrentIdentity identity,
        ConversationTurnQueueService queue, CancellationToken cancellationToken)
    {
        if (VersionError(expectedQueueVersion) is { } versionError) return versionError;
        // Empty text is decided with the entry's files (ConversationTurnQueueService.EditAsync).
        if (!string.IsNullOrWhiteSpace(request.Content) && FeatureEndpoints.TurnRequestError(request.Content, null) is { } invalid)
            return Results.BadRequest(new { error = invalid });
        var outcome = await queue.EditAsync(identity.User.Id, conversationId, entryId, request.Content, request.AttachmentIds,
            cancellationToken, request.SkillIds, expectedQueueVersion);
        return outcome.Status == TurnQueueStatus.Queued ? Results.Ok(outcome.Entry) : Failure(outcome);
    }

    private static async Task<IResult> DeleteAsync(Guid conversationId, Guid entryId, string? expectedQueueVersion, CurrentIdentity identity,
        ConversationTurnQueueService queue, CancellationToken cancellationToken)
    {
        if (VersionError(expectedQueueVersion) is { } versionError) return versionError;
        var outcome = await queue.DeleteAsync(identity.User.Id, conversationId, entryId, cancellationToken, expectedQueueVersion);
        return outcome.Status == TurnQueueStatus.Queued
            ? Results.Ok(new { attachmentIds = outcome.ReleasedAttachmentIds })
            : Failure(outcome);
    }

    internal static IResult EntryGone() => Results.NotFound(new
    {
        error = "This queued message is no longer waiting. It was already sent, steered or deleted.",
        code = "queue_entry_gone"
    });

    internal static IResult EntryChanged() => Results.Conflict(new
    {
        error = "This queued message changed. Review the latest version before trying again.",
        code = "queue_entry_changed"
    });

    private static IResult Failure(TurnQueueOutcome outcome) => outcome.Status switch
    {
        TurnQueueStatus.Gone => EntryGone(),
        TurnQueueStatus.Changed => EntryChanged(),
        TurnQueueStatus.Busy => Results.Conflict(new
        {
            error = "The queue was being sent while this change arrived. Try again.",
            code = "queue_busy"
        }),
        TurnQueueStatus.ContentConflict => FeatureEndpoints.AdmissionFailure(new(ConversationTurnAdmissionStatus.ContentConflict))!,
        TurnQueueStatus.AttachmentConflict => FeatureEndpoints.AdmissionFailure(new(ConversationTurnAdmissionStatus.AttachmentConflict))!,
        TurnQueueStatus.SkillConflict => FeatureEndpoints.AdmissionFailure(outcome.Admission ?? new(ConversationTurnAdmissionStatus.SkillConflict))!,
        TurnQueueStatus.InvalidContent => Results.BadRequest(new { error = "A queued message needs text or at least one file." }),
        _ => throw new InvalidOperationException($"Unexpected queue outcome '{outcome.Status}'.")
    };
}
