using System.Collections.Concurrent;
using Npgsql;

internal enum RunSteeringRequestStatus
{
    Steered,
    // Accepted durably for the run's next tool-group boundary (RunSteeringStore).
    Pending,
    // Was pending when the run ended, and became the conversation's next turn.
    NextTurn,
    Restart,
    NotFound,
    Terminal,
    ContentConflict,
    QueueEntryChanged,
    QueueEntryGone,
    DeliveryInProgress,
    TranscriptLimit,
    // The request is a queued message that holds files; it stays queued and is sent as a turn of its own.
    QueuedWithFiles,
    // A skill sent with the steering cannot be attached (retired, deleted, not the owner's, more than three).
    SkillUnavailable
}

internal sealed record RunSteeringRequestOutcome(
    RunSteeringRequestStatus Status,
    Guid? ConversationId = null,
    Guid? NextRunId = null,
    // With SkillUnavailable: the skills refused (SkillStore.UnattachableAsync).
    IReadOnlyList<UnavailableSkill>? UnavailableSkills = null,
    // On restart the server may still own the next turn through the queue.
    bool QueueRetained = false);

// Provider-neutral policy for an explicit in-flight user instruction. Native
// steering is used when the claimed provider advertises it. A provider whose
// tool loop Harness owns (deferred tool execution) receives the instruction at
// its next tool-group boundary, or as the next turn if the run ends first
// (RunSteeringStore). Every other active state (native Claude Code, whose tool
// loop runs inside the CLI) is cancelled so the caller can promote the
// instruction as a normal next turn without provider-specific branching.
//
// A request that names a waiting queued message (ConversationTurnQueueService: the same run and request ID, the same
// text) steers with that message: the queue entry itself becomes the steering request, so it is delivered once. Where
// the policy is to stop the run, the entry stays queued and the stopped run's commit sends it as the next turn.
internal sealed class RunSteeringService(
    IConfiguration configuration,
    ProviderPluginDescriptorCatalog providerPlugins,
    RunSteeringCoordinator steeringCoordinator,
    RunCancellationCoordinator cancellationCoordinator,
    AssistantDeltaBroadcaster broadcaster,
    UserNotificationBroadcaster notificationBroadcaster,
    GoalLedgerObserver? goalLedgerObserver = null)
{
    private const int MaxTranscriptBytes = 1_048_576;
    private const string NativeSteeringPreface = "The user sent an additional instruction while this run was in progress. "
        + "Incorporate it into the current work:\n\n";
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    // The server is a single replica. A native request has one writer from the commit that
    // exposes steer:pending through its final receipt, even if the run ends during delivery.
    // Entries disappear in finally. An orphan after process restart still uses durable recovery.
    private readonly ConcurrentDictionary<(Guid Run, string Request), byte> _nativeDeliveries = new();

    internal async Task<RunSteeringRequestOutcome> ApplyAsync(
        Guid ownerUserId,
        Guid runId,
        string requestId,
        string content,
        CancellationToken cancellationToken,
        // Skills attached to the instruction (a message the web had not yet handed to the server queue). A queued
        // message that is steered keeps the skills it was queued with instead.
        IReadOnlyList<Guid>? skillIds = null,
        string? expectedQueueVersion = null)
    {
        var skills = skillIds?.ToArray() ?? [];
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;

        const string stateSql = """
            SELECT r.conversation_id, r.status, COALESCE(r.provider_type, p.type),
                   (SELECT question.tool_execution_id
                    FROM pending_user_questions question
                    WHERE question.owner_user_id=r.owner_user_id
                      AND question.conversation_id=r.conversation_id),
                   EXISTS (SELECT 1 FROM team_members WHERE conversation_id=r.conversation_id)
                   OR EXISTS (SELECT 1 FROM cron_job_runs WHERE run_id=r.id)
                   OR EXISTS (SELECT 1 FROM execution_scopes scope
                       WHERE scope.id=r.execution_scope_id AND scope.kind<>'ordinary')
            FROM runs r
            INNER JOIN conversations c
              ON c.id=r.conversation_id AND c.owner_user_id=r.owner_user_id
            INNER JOIN providers p
              ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE r.id=@run AND r.owner_user_id=@owner
            FOR UPDATE OF r;
            """;
        Guid conversationId;
        string runStatus;
        string providerType;
        Guid? pendingQuestionExecutionId;
        bool restartOnly;
        await using (var state = new NpgsqlCommand(stateSql, connection, transaction))
        {
            state.Parameters.AddWithValue("run", runId);
            state.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await state.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new(RunSteeringRequestStatus.NotFound);
            conversationId = reader.GetGuid(0);
            runStatus = reader.GetString(1);
            providerType = reader.GetString(2);
            pendingQuestionExecutionId = reader.IsDBNull(3) ? null : reader.GetGuid(3);
            restartOnly = reader.GetBoolean(4);
        }

        // A queue that was held when this run began joins it here (under the run's row lock), so the request finds
        // the queued message it names instead of adding a second copy of it as steering.
        if (runStatus is "queued" or "running" && !restartOnly)
            await ConversationTurnQueueService.AdoptWaitingAsync(connection, transaction, conversationId, runId, cancellationToken);

        // Sample before reading the receipt. This transaction holds the run lock, so no new
        // delivery can begin. An earlier delivery can finish while the read is in flight.
        var deliveryKey = (runId, requestId);
        var delivering = _nativeDeliveries.ContainsKey(deliveryKey);
        const string replaySql = $"""
            SELECT content, disposition, delivery_status, promoted_run_id, cardinality(attachment_ids),
                   @version IS NULL OR {ConversationTurnQueueService.QueueVersionSql}=@version
            FROM run_steering_requests s
            WHERE run_id=@run AND request_id=@request_id;
            """;
        string? replayDisposition = null;
        string? replayDeliveryStatus = null;
        Guid? promotedRunId = null;
        await using (var replay = new NpgsqlCommand(replaySql, connection, transaction))
        {
            replay.Parameters.AddWithValue("run", runId);
            replay.Parameters.AddWithValue("request_id", requestId);
            replay.Parameters.Add("version", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)expectedQueueVersion ?? DBNull.Value;
            await using var reader = await replay.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.GetBoolean(5))
                    return new(RunSteeringRequestStatus.QueueEntryChanged, conversationId);
                if (!string.Equals(reader.GetString(0), content, StringComparison.Ordinal))
                    return new(RunSteeringRequestStatus.ContentConflict, conversationId);
                replayDisposition = reader.GetString(1);
                replayDeliveryStatus = reader.GetString(2);
                if (delivering && replayDisposition == "steer" && replayDeliveryStatus == "pending")
                    return new(RunSteeringRequestStatus.DeliveryInProgress, conversationId);
                promotedRunId = reader.IsDBNull(3) ? null : reader.GetGuid(3);
                // Files are sent with a turn, never with steering.
                if (replayDisposition == "queued" && reader.GetInt32(4) > 0)
                    return new(RunSteeringRequestStatus.QueuedWithFiles, conversationId);
            }
            else if (expectedQueueVersion is not null)
            {
                // Conditional steering names an existing entry. Never turn a stale click into a
                // new instruction after another client deletes it or it moves to a different run.
                return new(RunSteeringRequestStatus.QueueEntryGone, conversationId);
            }
        }
        // A waiting queued message (found under the run lock) is accepted like a new request, by changing its row
        // instead of inserting one. On an ended run (its queue is held) it stays as it is: the run is terminal below.
        var queued = replayDisposition == "queued";
        if (queued) replayDisposition = null;
        if (replayDisposition is null && !queued
            && await SkillStore.UnattachableAsync(connection, transaction, ownerUserId, skills, cancellationToken) is { } unavailable)
            return new(RunSteeringRequestStatus.SkillUnavailable, conversationId, UnavailableSkills: unavailable);

        // Boundary requests replay their recorded outcome, whatever the run's state.
        switch (replayDisposition, replayDeliveryStatus)
        {
            case ("boundary", "delivered"):
                await transaction.CommitAsync(cancellationToken);
                return new(RunSteeringRequestStatus.Steered, conversationId);
            case ("boundary", _):
                await transaction.CommitAsync(cancellationToken);
                return new(RunSteeringRequestStatus.Pending, conversationId);
            case ("next_turn", _):
                await transaction.CommitAsync(cancellationToken);
                return new(RunSteeringRequestStatus.NextTurn, conversationId, promotedRunId);
        }

        if (replayDisposition == "restart")
        {
            await transaction.CommitAsync(cancellationToken);
            broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
            return new(RunSteeringRequestStatus.Restart, conversationId);
        }
        if (replayDisposition == "steer" && replayDeliveryStatus == "delivered")
        {
            await transaction.CommitAsync(cancellationToken);
            broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
            return new(RunSteeringRequestStatus.Steered, conversationId);
        }
        if (runStatus is not ("queued" or "running"))
        {
            if (replayDisposition == "steer" && replayDeliveryStatus == "pending")
            {
                await ConvertPendingToRestartAsync(
                    connection, transaction, runId, requestId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new(RunSteeringRequestStatus.Restart, conversationId);
            }
            return new(RunSteeringRequestStatus.Terminal, conversationId);
        }

        var known = providerPlugins.TryGet(providerType, out var descriptor);
        var canSteer = runStatus == "running" && known
            && descriptor!.Supports(ProviderCapabilities.RunSteering);
        // Boundary steering needs an ordinary next turn to fall back to. A delegated
        // child conversation accepts no direct user turns, and a scheduled
        // invocation (or another isolated occurrence) owns its conversation's
        // admission through the scheduler, so those keep the restart policy.
        if (!canSteer && replayDisposition is null && known && !restartOnly
            && descriptor!.Supports(ProviderCapabilities.DeferredToolExecution)
            && !descriptor.Supports(ProviderCapabilities.RunSteering))
        {
            // A request ID already used for a turn of this conversation belongs to that turn.
            if (await ExistingTurnAsync(connection, transaction, conversationId, requestId, content,
                    cancellationToken) is { } existing)
                return existing.SameContent
                    ? new(RunSteeringRequestStatus.NextTurn, conversationId, existing.RunId)
                    : new(RunSteeringRequestStatus.ContentConflict, conversationId);
            if (await ExceedsBudgetAsync(connection, transaction, runId, content, cancellationToken))
                return new(RunSteeringRequestStatus.TranscriptLimit, conversationId);
            if (queued)
                await ConvertQueuedAsync(connection, transaction, runId, requestId, "boundary", cancellationToken);
            else
                await InsertRequestAsync(
                    connection, transaction, ownerUserId, conversationId, runId,
                    requestId, content, "boundary", "pending", cancellationToken, skills);
            await transaction.CommitAsync(cancellationToken);
            broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
            return new(RunSteeringRequestStatus.Pending, conversationId);
        }
        if (!canSteer)
        {
            var cancellation = await RunCancellationPersistence.CancelInTransactionAsync(
                connection, transaction, ownerUserId, runId, cancellationToken);
            if (cancellation is null)
                return new(RunSteeringRequestStatus.Terminal, conversationId);
            if (replayDisposition == "steer")
                await ConvertPendingToRestartAsync(
                    connection, transaction, runId, requestId, cancellationToken);
            // A queued message stays queued: this commit ends the run and sends it as the next turn.
            else if (!queued)
                await InsertRequestAsync(
                    connection, transaction, ownerUserId, conversationId, runId,
                    requestId, content, "restart", "delivered", cancellationToken, skills);
            await transaction.CommitAsync(cancellationToken);

            if (cancellation.StartedAt is not null)
                cancellationCoordinator.Cancel(runId);
            broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
            broadcaster.Complete(ownerUserId, conversationId, runId);
            return new(RunSteeringRequestStatus.Restart, conversationId, QueueRetained: queued);
        }

        if (replayDisposition is null)
        {
            if (await ExceedsBudgetAsync(connection, transaction, runId, content, cancellationToken))
                return new(RunSteeringRequestStatus.TranscriptLimit, conversationId);
            if (queued)
                await ConvertQueuedAsync(connection, transaction, runId, requestId, "steer", cancellationToken);
            else
                await InsertRequestAsync(
                    connection, transaction, ownerUserId, conversationId, runId,
                    requestId, content, "steer", "pending", cancellationToken, skills);
        }
        if (!_nativeDeliveries.TryAdd(deliveryKey, 0))
            return new(RunSteeringRequestStatus.DeliveryInProgress, conversationId);
        try
        {
            await ownerDb.CommitAsync(cancellationToken);
            // Release this connection before waiting for the provider. Settlement uses its own.
            await ownerDb.DisposeAsync();
            return await DeliverNativeAsync(ownerUserId, conversationId, runId, requestId, content,
                queued || expectedQueueVersion is not null, pendingQuestionExecutionId);
        }
        finally
        {
            _nativeDeliveries.TryRemove(deliveryKey, out _);
        }
    }

    private async Task<RunSteeringRequestOutcome> DeliverNativeAsync(Guid ownerUserId, Guid conversationId, Guid runId,
        string requestId, string content, bool queued, Guid? pendingQuestionExecutionId)
    {
        bool accepted;
        using (var delivery = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try
            {
                accepted = await steeringCoordinator.TrySteerAsync(
                    runId, requestId,
                    NativeSteeringPreface + content,
                    delivery.Token);
            }
            catch (Exception)
            {
                accepted = false;
            }
        }
        if (!accepted)
        {
            using var fallbackCommit =
                new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var retained = await FallbackPendingToRestartAsync(
                ownerUserId, conversationId, runId, requestId, queued,
                fallbackCommit.Token);
            return new(RunSteeringRequestStatus.Restart, conversationId, QueueRetained: retained);
        }
        // The native provider acknowledged the exact active turn. Finish its
        // durable receipt even if the HTTP client disconnected during handoff.
        using var deliveryCommit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var clearedPendingQuestion = await MarkDeliveredAsync(
            ownerUserId, conversationId, runId, requestId, content,
            pendingQuestionExecutionId, deliveryCommit.Token);
        broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        goalLedgerObserver?.NotifyEvidence(ownerUserId, conversationId);
        if (clearedPendingQuestion)
            notificationBroadcaster.NotifyAttentionChanged(ownerUserId);
        new ContextInjectionRecorder(_connectionString, ownerUserId, conversationId, runId, null).CaptureWireText(
            new("steering", "Native steering preface", "native_steer", NativeSteeringPreface.TrimEnd(), "after"));
        return new(RunSteeringRequestStatus.Steered, conversationId);
    }

    private static async Task<(Guid RunId, bool SameContent)?> ExistingTurnAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid conversationId,
        string requestId,
        string content,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, request_content_sha256 IS NOT DISTINCT FROM sha256(convert_to(@content, 'UTF8'))
            FROM runs WHERE conversation_id=@conversation AND request_id=@request_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("request_id", requestId);
        command.Parameters.AddWithValue("content", content);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetBoolean(1)) : null;
    }

    // Pending native and boundary requests, and reserved wake steering, share
    // the run's input-message capacity.
    private static async Task<bool> ExceedsBudgetAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid runId,
        string content,
        CancellationToken cancellationToken)
    {
        var budget = await ConversationWakeStore.ReadSteeringBudgetAsync(
            connection, transaction, runId, null, cancellationToken);
        var additionBytes = System.Text.Encoding.UTF8.GetByteCount(RunSteeringStore.Addition + content);
        return budget.OccupiedBytes > MaxTranscriptBytes - additionBytes;
    }

    private static async Task InsertRequestAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        Guid runId,
        string requestId,
        string content,
        string disposition,
        string deliveryStatus,
        CancellationToken cancellationToken,
        Guid[] skills)
    {
        // The skills join the run's message when the steering is delivered (run_steering_requests_skills_delivered).
        const string sql = """
            INSERT INTO run_steering_requests (
                id, owner_user_id, conversation_id, run_id, request_id, content,
                disposition, delivery_status, delivered_at, skill_ids)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, @request_id,
                    @content, @disposition, @delivery_status,
                    CASE WHEN @delivery_status='delivered'
                         THEN clock_timestamp() ELSE NULL END, @skills)
            ON CONFLICT (run_id, request_id) DO NOTHING;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("skills", skills);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("request_id", requestId);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("disposition", disposition);
        command.Parameters.AddWithValue("delivery_status", deliveryStatus);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // The run row lock is held: the entry is still waiting on this run.
    private static async Task ConvertQueuedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        string requestId, string disposition, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE run_steering_requests SET disposition=@disposition
            WHERE run_id=@run AND request_id=@request_id AND disposition='queued' AND delivery_status='pending';
            """, connection, transaction);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("request_id", requestId);
        command.Parameters.AddWithValue("disposition", disposition);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("A queued message changed while it was being steered.");
    }

    private static async Task RequeueUndeliveredAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        string requestId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE run_steering_requests SET disposition='queued'
            WHERE run_id=@run AND request_id=@request_id AND disposition='steer' AND delivery_status='pending';
            """, connection, transaction);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("request_id", requestId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Pending steering request could not return to the queue.");
    }

    private async Task<bool> MarkDeliveredAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid runId,
        string requestId,
        string content,
        Guid? pendingQuestionExecutionId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH delivered AS (
                UPDATE run_steering_requests
                SET delivery_status='delivered', delivered_at=clock_timestamp()
                WHERE run_id=@run AND request_id=@request_id
                  AND disposition='steer' AND delivery_status='pending'
                RETURNING run_id
            )
            UPDATE messages message
            SET content=message.content || @addition
            FROM delivered
            WHERE message.run_id=delivered.run_id AND message.role='user';
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await ConversationInputMutation.MarkAppendAsync(connection, transaction,
            "user_steering", requestId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("request_id", requestId);
        command.Parameters.AddWithValue("addition", RunSteeringStore.Addition + content);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            // A delivered replay has already performed this exact append.
            const string replaySql = """
                SELECT delivery_status='delivered'
                FROM run_steering_requests
                WHERE run_id=@run AND request_id=@request_id
                  AND disposition='steer';
                """;
            await using var replay = new NpgsqlCommand(replaySql, connection, transaction);
            replay.Parameters.AddWithValue("run", runId);
            replay.Parameters.AddWithValue("request_id", requestId);
            if (await replay.ExecuteScalarAsync(cancellationToken) is not true)
                throw new InvalidOperationException(
                    "Steering delivery could not be committed to the transcript.");
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        // A provider-acknowledged steering follow-up is durable user activity just
        // like a newly admitted turn. Clear an older ask_user in the same atomic
        // receipt so a crash cannot leave the conversation stuck as needing input.
        var clearedPendingQuestion = pendingQuestionExecutionId is not null
            && await PendingUserQuestionStore.ClearAsync(
                connection, transaction, ownerUserId, conversationId,
                pendingQuestionExecutionId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return clearedPendingQuestion;
    }

    private static async Task ConvertPendingToRestartAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid runId,
        string requestId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE run_steering_requests
            SET disposition='restart', delivery_status='delivered',
                delivered_at=clock_timestamp()
            WHERE run_id=@run AND request_id=@request_id
              AND disposition='steer' AND delivery_status='pending';
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("request_id", requestId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1) return;
        await using var replay = new NpgsqlCommand("""
            SELECT disposition='restart' AND delivery_status='delivered'
            FROM run_steering_requests
            WHERE run_id=@run AND request_id=@request_id;
            """, connection, transaction);
        replay.Parameters.AddWithValue("run", runId);
        replay.Parameters.AddWithValue("request_id", requestId);
        if (await replay.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException(
                "Pending steering request could not transition to restart fallback.");
    }

    private async Task<bool> FallbackPendingToRestartAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid runId,
        string requestId,
        bool queued,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var cancellation = await RunCancellationPersistence.CancelInTransactionAsync(
            connection, transaction, ownerUserId, runId, cancellationToken);
        // A queued message that could not be steered goes back to the queue while its run is still this commit's to
        // end: the stopped run's promotion then sends it as the next turn. With the run already ended, the receipt
        // is the restart one and the client sends the message as a new turn.
        if (queued && cancellation is not null)
            await RequeueUndeliveredAsync(connection, transaction, runId, requestId, cancellationToken);
        else
            await ConvertPendingToRestartAsync(
                connection, transaction, runId, requestId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (cancellation?.StartedAt is not null)
            cancellationCoordinator.Cancel(runId);
        broadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        broadcaster.Complete(ownerUserId, conversationId, runId);
        return queued && cancellation is not null;
    }
}
