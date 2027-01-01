using Npgsql;

internal enum ConversationTurnAdmissionStatus
{
    Admitted,
    Replayed,
    NotFound,
    SubagentReadOnly,
    ContentConflict,
    AttachmentConflict,
    // An attached skill is not one of the owner's attachable skills (retired, deleted, more than three), or a replay
    // names other skills than the turn it repeats.
    SkillConflict,
    ProviderDisabled,
    ProviderUnsupported,
    Busy,
    CompactionPending,
    WakePending,
    RequestConflict,
    SourceRemoved,
    SourceChanged,
    AgentNameNotPresent,
    StaleQuestion,
    ScopeSelectionRequired,
    SelectionChanged
}

internal sealed record ConversationTurnAdmissionOutcome(
    ConversationTurnAdmissionStatus Status,
    Guid? ConversationId = null,
    Guid? MessageId = null,
    Guid? RunId = null,
    // Set with ProviderDisabled and ProviderUnsupported, for the surface that words the refusal.
    RefusedConversationProvider? RefusedProvider = null,
    // Set with SkillConflict when particular skills were refused (SkillStore.UnattachableAsync).
    IReadOnlyList<UnavailableSkill>? UnavailableSkills = null,
    // Set with AgentNameNotPresent when the message names the agent without calling it
    // (ChannelAgentNameMatcher.NameMentionedDetail).
    string? DispositionDetail = null);

/// <summary>
/// The conversation's provider that admission refused: disabled, or (after its Use for changed) no longer for
/// conversations. <c>PersonalDefault</c>: it is the owner's own Chat preference, which keeps naming it for new
/// conversations (harness_effective_chat_provider returns a disabled choice as it is) until the owner chooses another.
/// </summary>
internal sealed record RefusedConversationProvider(string Name, bool PersonalDefault)
{
    private static string Cause(ConversationTurnAdmissionStatus status) =>
        status == ConversationTurnAdmissionStatus.ProviderDisabled ? "is disabled" : "is no longer used for conversations";

    /// <summary>The refusal shown to the signed-in owner (web).</summary>
    internal string OwnerMessage(ConversationTurnAdmissionStatus status) => PersonalDefault
        ? $"Your default provider {Name} {Cause(status)}. Choose another under Account → Providers, then choose a provider for this conversation or start a new one."
        : status == ConversationTurnAdmissionStatus.ProviderDisabled
            ? $"This conversation's provider {Name} is disabled. Choose another provider for this conversation."
            : $"This conversation's provider {Name} is no longer used for conversations. Choose another provider for this conversation, or ask an Administrator to change its Use for in Settings → Providers.";

    /// <summary>
    /// The refusal for a new conversation that would take the owner's own Chat preference (no provider named): null
    /// when the preference is usable or absent. The preference is never replaced by the instance default (recorded
    /// rule), so without this the conversation is created on it and refused at its first turn.
    /// </summary>
    internal static async Task<string?> UnusablePersonalDefaultAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid ownerUserId, ProviderPluginDescriptorCatalog providerPlugins, CancellationToken cancellationToken)
    {
        // The same row harness_effective_chat_provider chooses for this owner: a retiring preference no longer counts.
        await using var command = new NpgsqlCommand("""
            SELECT p.enabled, p.type, (p.configuration->'useFor')::text, p.name
            FROM provider_defaults d
            INNER JOIN providers p ON p.id=d.default_chat_provider_id AND p.retiring_at IS NULL
            WHERE d.owner_user_id=@owner_user_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var status = !reader.GetBoolean(0) ? ConversationTurnAdmissionStatus.ProviderDisabled
            : !providerPlugins.TryGet(reader.GetString(1), out var descriptor)
              || !descriptor.Supports(ProviderPurpose.Chat, ProviderUsage.FromStored(reader.IsDBNull(2) ? null : reader.GetString(2)))
                ? ConversationTurnAdmissionStatus.ProviderUnsupported
                : (ConversationTurnAdmissionStatus?)null;
        return status is { } refused ? $"Your default provider {reader.GetString(3)} {Cause(refused)}. Choose another under Account → Providers." : null;
    }

    /// <summary>The refusal posted to a bound channel, whose readers need not be the binding's owner.</summary>
    internal string ChannelMessage(ConversationTurnAdmissionStatus status) =>
        $"Harness could not accept that message because this conversation's chat provider {Name} {Cause(status)}. "
        + (PersonalDefault
            ? "The binding's owner can choose another provider for the binding under Channels, and another default under Account → Providers."
            : "The binding's owner can choose another provider for the binding under Channels.");
}

internal sealed class ConversationTurnAdmissionService(
    IConfiguration configuration,
    ProviderPluginDescriptorCatalog providerPlugins,
    RunWorkerWakeSignal runWorkerWakeSignal,
    AssistantDeltaBroadcaster deltaBroadcaster,
    UserNotificationBroadcaster? notificationBroadcaster = null,
    IPendingConversationRewindSource? pendingRewinds = null)
{
    private readonly IPendingConversationRewindSource _pendingRewinds =
        pendingRewinds ?? NoPendingConversationRewindSource.Instance;
    private const string ActiveSql = "SELECT EXISTS (SELECT 1 FROM runs WHERE conversation_id = @conversation_id AND status IN ('queued', 'running'))";
    private const string CompactionSql = "SELECT EXISTS (SELECT 1 FROM conversation_compactions WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id AND status = 'pending')";
    // The rest of a long delivery (reports an earlier turn had no room for, the next part of one) lets the user go first.
    private static string DueWake(string only) => $"SELECT EXISTS (SELECT 1 FROM conversation_wakes wake WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id AND delivered_at IS NULL AND wake_at <= clock_timestamp() AND offered_run_id IS NULL AND part_ends IS NULL AND {ConversationWakeStore.AutonomousWakeSql}{only})";
    private static readonly string DueWakeSql = DueWake("");
    // A /goal that comes between two turns of a goal: its turn replaces the follow-up that is due (UnsuppressedWakeSql).
    private static readonly string DueBesideFollowUpSql = DueWake(" AND wake.kind NOT IN ('goal','ledger')");

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // The contention admission would currently report (Busy, CompactionPending or
    // WakePending), read without locks. Advisory: callers with costly preparation
    // (command interpolation) defer it; admission itself remains authoritative.
    internal async Task<ConversationTurnAdmissionStatus?> PreflightContentionAsync(
        Guid ownerUserId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        foreach (var (sql, status) in new[]
                 {
                     (ActiveSql, ConversationTurnAdmissionStatus.Busy),
                     (CompactionSql, ConversationTurnAdmissionStatus.CompactionPending)
                 })
        {
            if (await ExistsAsync(sql)) return status;
        }
        if (!await ExistsAsync(DueWakeSql)) return null;
        // Due wakes are held, not pending, while a rewind is pending: the admission
        // applies the rewind and revokes them. The source contract needs the lock.
        var transaction = ownerDb.Transaction;
        await using (var conversation = new NpgsqlCommand(
            "SELECT 1 FROM conversations WHERE id=@conversation_id AND owner_user_id=@owner_user_id FOR UPDATE",
            connection, transaction))
        {
            conversation.Parameters.AddWithValue("conversation_id", conversationId);
            conversation.Parameters.AddWithValue("owner_user_id", ownerUserId);
            if (await conversation.ExecuteScalarAsync(cancellationToken) is null) return null;
        }
        return await _pendingRewinds.FindPendingAsync(connection, transaction, conversationId, cancellationToken) is null
            ? ConversationTurnAdmissionStatus.WakePending : null;

        async Task<bool> ExistsAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
    }

    // The skills a queued message sent, when the run is the turn its queue entry was promoted to (RunSteeringStore's
    // promotion gives the run the entry's request ID); null otherwise.
    private static async Task<Guid[]?> PromotedRequestSkillsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid runId, string requestId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT skill_ids FROM run_steering_requests
            WHERE owner_user_id=@owner AND promoted_run_id=@run AND request_id=@request AND disposition='next_turn'
            ORDER BY delivered_at, id LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("request", requestId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid[];
    }

    internal async Task<ConversationTurnAdmissionOutcome> AdmitAsync(
        Guid ownerUserId,
        Guid conversationId,
        string content,
        string? requestId,
        IReadOnlyList<Guid>? attachmentIds,
        CancellationToken cancellationToken,
        Guid? expectedQuestionId = null,
        Guid? resumeRunId = null,
        CommandModelSelection? modelSelection = null,
        IReadOnlyList<Guid>? skillIds = null,
        ConversationGoalStart? goal = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        ConversationTurnAdmissionOutcome outcome;
        try
        {
            outcome = await AdmitInTransactionAsync(
                connection, transaction, ownerUserId, conversationId,
                content, requestId, attachmentIds, cancellationToken, expectedQuestionId, resumeRunId,
                modelSelection, skillIds: skillIds, goal: goal);
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "runs_one_active_per_conversation_idx")
        {
            return new(ConversationTurnAdmissionStatus.Busy);
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "runs_conversation_request_id_idx")
        {
            return new(ConversationTurnAdmissionStatus.RequestConflict);
        }
        if (outcome.Status == ConversationTurnAdmissionStatus.Admitted)
        {
            await transaction.CommitAsync(cancellationToken);
            NotifyAdmitted(ownerUserId, conversationId);
        }
        return outcome;
    }

    // After a caller commits an AdmitInTransactionAsync admission of its own.
    internal void NotifyAdmitted(Guid ownerUserId, Guid conversationId)
    {
        runWorkerWakeSignal.Signal();
        deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        notificationBroadcaster?.NotifyAttentionChanged(ownerUserId);
    }

    internal async Task<ConversationTurnAdmissionOutcome> AdmitInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        string content,
        string? requestId,
        IReadOnlyList<Guid>? attachmentIds,
        CancellationToken cancellationToken,
        Guid? expectedQuestionId = null,
        Guid? resumeRunId = null,
        CommandModelSelection? modelSelection = null,
        PendingConversationRewind? editRewind = null,
        Guid? channelSourceEventId = null,
        // The turn replaces one of the ordinary context's own turns (ConversationTurnEditService): with or without
        // editRewind, it continues that context and is never asked to choose one.
        bool editedTurn = false,
        // Skills the person attached to this message (SkillStore.MaximumAttachedSkills at most), delivered with it.
        IReadOnlyList<Guid>? skillIds = null,
        // The goal this message gives the conversation (/goal), stored with its turn.
        ConversationGoalStart? goal = null)
    {
        var skills = skillIds?.ToArray() ?? [];
        if (expectedQuestionId is not null && resumeRunId is not null)
            return new(ConversationTurnAdmissionStatus.RequestConflict);
        // An edited turn's transcript rewind (ConversationTurnEditService) is applied exactly where
        // a pending one is; it never answers a question or resumes another context.
        if (editRewind is not null && (expectedQuestionId is not null || resumeRunId is not null || !editRewind.HidesTarget))
            throw new ArgumentException("An edited turn's rewind hides its target and admits an ordinary turn.", nameof(editRewind));
        if (editedTurn && (expectedQuestionId is not null || resumeRunId is not null))
            throw new ArgumentException("An edited turn admits an ordinary turn.", nameof(editedTurn));
        var attachments = attachmentIds?.ToArray() ?? [];
        if (attachments.Length > AttachmentLimits.MaxFilesPerTurn
            || attachments.Any(id => id == Guid.Empty)
            || attachments.Distinct().Count() != attachments.Length)
            return new(ConversationTurnAdmissionStatus.AttachmentConflict);
        const string lockSql = """
            SELECT p.enabled, p.type, EXISTS(SELECT 1 FROM team_members WHERE conversation_id=c.id),
                (p.configuration->'useFor')::text, p.name,
                EXISTS(SELECT 1 FROM provider_defaults d WHERE d.owner_user_id=c.owner_user_id AND d.default_chat_provider_id=p.id)
            FROM conversations c
            INNER JOIN providers p
                ON p.id = c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE c.id = @conversation_id AND c.owner_user_id = @owner_user_id
            FOR UPDATE OF c;
            """;
        const string replaySql = """
            SELECT m.id,
                CASE WHEN r.request_content_sha256 IS NULL THEN m.content=@content
                     ELSE r.request_content_sha256=sha256(convert_to(@content, 'UTF8')) END,
                r.id, r.request_answer_to_question_id IS NOT DISTINCT FROM @question_id
                    AND r.request_resume_run_id IS NOT DISTINCT FROM @resume_run_id,
                r.request_skill_ids
            FROM runs r
            INNER JOIN messages m
                ON m.run_id = r.id
               AND m.owner_user_id = r.owner_user_id
               AND m.conversation_id = r.conversation_id
               AND m.role = 'user'
            WHERE r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id
              AND r.request_id = @request_id;
            """;
        const string runSql = """
            INSERT INTO runs (id, owner_user_id, conversation_id, request_id, request_content_sha256, request_skill_ids, request_answer_to_question_id, request_resume_run_id, execution_scope_id, status)
            VALUES (@id, @owner_user_id, @conversation_id, @request_id,
                CASE WHEN @request_id IS NULL THEN NULL ELSE sha256(convert_to(@content, 'UTF8')) END,
                CASE WHEN @request_id IS NULL THEN NULL ELSE @skills END,
                @question_id, @resume_run_id, @scope_id, 'queued');
            """;
        const string messageSql = "INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content) VALUES (@id, @owner_user_id, @conversation_id, @run_id, 0, 'user', @content)";

        // The owner's writer mutex. NO KEY UPDATE still excludes the owner's other writers and a disable
        // (FOR UPDATE), but not the key shares that claims and foreign-key inserts of this owner hold.
        await using (var ownerLock = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner_user_id FOR NO KEY UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await ownerLock.ExecuteScalarAsync(cancellationToken);
        }
        await using (var command = new NpgsqlCommand(lockSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new(ConversationTurnAdmissionStatus.NotFound);
            if (reader.GetBoolean(2)) return new(ConversationTurnAdmissionStatus.SubagentReadOnly);
            var enabled = reader.GetBoolean(0);
            var providerType = reader.GetString(1);
            var useFor = ProviderUsage.FromStored(reader.IsDBNull(3) ? null : reader.GetString(3));
            var refused = new RefusedConversationProvider(reader.GetString(4), reader.GetBoolean(5));
            await reader.DisposeAsync();
            if (requestId is not null)
            {
                await using var replay = new NpgsqlCommand(replaySql, connection, transaction);
                replay.Parameters.AddWithValue("owner_user_id", ownerUserId);
                replay.Parameters.AddWithValue("conversation_id", conversationId);
                replay.Parameters.AddWithValue("request_id", requestId);
                replay.Parameters.AddWithValue("content", content);
                replay.Parameters.Add("question_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)expectedQuestionId ?? DBNull.Value;
                replay.Parameters.Add("resume_run_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)resumeRunId ?? DBNull.Value;
                await using var replayReader = await replay.ExecuteReaderAsync(cancellationToken);
                if (await replayReader.ReadAsync(cancellationToken))
                {
                    if (!replayReader.GetBoolean(1))
                        return new(ConversationTurnAdmissionStatus.ContentConflict);
                    if (!replayReader.GetBoolean(3))
                        return new(ConversationTurnAdmissionStatus.RequestConflict);
                    var replayMessageId = replayReader.GetGuid(0);
                    var replayRunId = replayReader.GetGuid(2);
                    var replaySkills = replayReader.IsDBNull(4) ? null : replayReader.GetFieldValue<Guid[]>(4);
                    await replayReader.DisposeAsync();
                    var replayAttachments = await ReadAttachmentIdsAsync(
                        connection, transaction, ownerUserId, conversationId,
                        replayMessageId, cancellationToken);
                    if (!replayAttachments.SequenceEqual(attachments))
                        return new(ConversationTurnAdmissionStatus.AttachmentConflict);
                    // The skills this request sent, as recorded with it: steering that joined skills to the message
                    // since, or a sent skill deleted since, leaves the request the same. A queued message promoted to a
                    // turn recorded them on its queue entry (skill_ids, as sent). Only a run admitted before schema 28
                    // has neither, and is compared with its message's attachments, as that schema did.
                    replaySkills ??= await PromotedRequestSkillsAsync(connection, transaction, ownerUserId, replayRunId, requestId, cancellationToken)
                        ?? await SkillStore.AttachedAsync(connection, transaction, replayMessageId, cancellationToken);
                    if (!replaySkills.SequenceEqual(skills))
                        return new(ConversationTurnAdmissionStatus.SkillConflict);
                    return new(ConversationTurnAdmissionStatus.Replayed, conversationId,
                        replayMessageId, replayRunId);
                }
            }
            if (!enabled)
                return new(ConversationTurnAdmissionStatus.ProviderDisabled, RefusedProvider: refused);
            if (!providerPlugins.TryGet(providerType, out var descriptor)
                || !descriptor.Supports(ProviderPurpose.Chat, useFor))
                return new(ConversationTurnAdmissionStatus.ProviderUnsupported, RefusedProvider: refused);
        }
        if (modelSelection is not null)
        {
            // A command template's model joins this admission: it changes only the
            // selection it was checked against, and rolls back with a refused admission.
            await using var select = new NpgsqlCommand("""
                UPDATE conversations SET selected_model=@model, reasoning_effort=NULL
                WHERE id=@conversation_id AND owner_user_id=@owner_user_id
                  AND provider_id=@provider_id AND selected_model=@expected_model
                  AND reasoning_effort IS NOT DISTINCT FROM @expected_reasoning;
                """, connection, transaction);
            select.Parameters.AddWithValue("model", modelSelection.Model);
            select.Parameters.AddWithValue("conversation_id", conversationId);
            select.Parameters.AddWithValue("owner_user_id", ownerUserId);
            select.Parameters.AddWithValue("provider_id", modelSelection.ProviderId);
            select.Parameters.AddWithValue("expected_model", modelSelection.ExpectedModel);
            select.Parameters.Add("expected_reasoning", NpgsqlTypes.NpgsqlDbType.Text).Value =
                (object?)modelSelection.ExpectedReasoning ?? DBNull.Value;
            if (await select.ExecuteNonQueryAsync(cancellationToken) != 1)
                return new(ConversationTurnAdmissionStatus.SelectionChanged);
        }
        if (expectedQuestionId is { } questionId)
        {
            // The route has been authorized and the conversation is locked. Lock
            // the exact pending question through admission/clear so an old card
            // cannot answer a different question or become an ordinary new turn.
            await using var question = new NpgsqlCommand("""
                SELECT 1 FROM pending_user_questions
                WHERE owner_user_id=@owner AND conversation_id=@conversation
                  AND tool_execution_id=@question
                FOR UPDATE;
                """, connection, transaction);
            question.Parameters.AddWithValue("owner", ownerUserId);
            question.Parameters.AddWithValue("conversation", conversationId);
            question.Parameters.AddWithValue("question", questionId);
            if (await question.ExecuteScalarAsync(cancellationToken) is null)
                return new(ConversationTurnAdmissionStatus.StaleQuestion);
        }
        Guid executionScopeId;
        await using (var scope = new NpgsqlCommand("""
            SELECT scope.id, scope.kind,
                EXISTS (SELECT 1 FROM runs latest JOIN execution_scopes ls ON ls.id=latest.execution_scope_id
                    WHERE latest.id=(SELECT id FROM runs WHERE conversation_id=@conversation
                        ORDER BY created_at DESC,id DESC LIMIT 1) AND ls.kind<>'ordinary')
            FROM execution_scopes scope
            WHERE scope.owner_user_id=@owner AND scope.conversation_id=@conversation
                AND scope.kind<>'legacy_unknown'
                AND CASE WHEN @question IS NOT NULL THEN scope.id=(
                    SELECT r.execution_scope_id FROM pending_user_questions q JOIN runs r ON r.id=q.run_id
                    WHERE q.tool_execution_id=@question AND q.conversation_id=@conversation)
                WHEN @resume IS NOT NULL THEN scope.id=(
                    SELECT execution_scope_id FROM runs WHERE id=@resume AND conversation_id=@conversation)
                ELSE scope.kind='ordinary' END
            FOR UPDATE OF scope;
            """, connection, transaction))
        {
            scope.Parameters.AddWithValue("owner", ownerUserId);
            scope.Parameters.AddWithValue("conversation", conversationId);
            scope.Parameters.Add("question", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)expectedQuestionId ?? DBNull.Value;
            scope.Parameters.Add("resume", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)resumeRunId ?? DBNull.Value;
            await using var reader = await scope.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)
                // An edited turn names its context itself: the ordinary one its target belongs to. That holds for a
                // coding conversation's edit too, whose rewind is already recorded (pending) and whose files are
                // already restored when this runs: it must not be refused for a choice it has no way to give.
                || (expectedQuestionId is null && resumeRunId is null && editRewind is null && !editedTurn && reader.GetBoolean(2)))
                return new(ConversationTurnAdmissionStatus.ScopeSelectionRequired);
            executionScopeId = reader.GetGuid(0);
        }
        await using (var active = new NpgsqlCommand(ActiveSql, connection, transaction))
        {
            active.Parameters.AddWithValue("conversation_id", conversationId);
            if ((bool)(await active.ExecuteScalarAsync(cancellationToken))!)
                return new(ConversationTurnAdmissionStatus.Busy);
        }
        // Manual compaction is intentionally durable and asynchronous. Do not
        // admit a new turn against the old projection while it is still pending;
        // otherwise the first provider preflight can fail before the replacement
        // summary becomes active.
        await using (var compaction = new NpgsqlCommand(CompactionSql, connection, transaction))
        {
            compaction.Parameters.AddWithValue("conversation_id", conversationId);
            compaction.Parameters.AddWithValue("owner_user_id", ownerUserId);
            if ((bool)(await compaction.ExecuteScalarAsync(cancellationToken))!)
                return new(ConversationTurnAdmissionStatus.CompactionPending);
        }
        // A pending files-and-conversation rewind becomes final with this turn (its
        // redo window ends here). Applying it first also revokes the autonomous
        // wakes it held, so they cannot outrank the turn that hides their origin.
        if (await _pendingRewinds.HoldsGitOperationAsync(connection, transaction, conversationId, cancellationToken))
            return new(ConversationTurnAdmissionStatus.Busy);
        var rewind = await _pendingRewinds.FindPendingAsync(connection, transaction, conversationId, cancellationToken);
        if (rewind is not null && editRewind is not null)
            throw new InvalidOperationException("An edited turn's rewind cannot be admitted while another rewind is pending.");
        var pendingRewind = rewind;
        rewind ??= editRewind;
        if (rewind is not null)
            await TranscriptVisibility.ApplyAsync(
                connection, transaction, ownerUserId, conversationId, rewind, cancellationToken);
        // A question hidden by this rewind, or by one applied earlier from another execution
        // scope, is stale even while its pending row still exists.
        if (expectedQuestionId is { } answered)
        {
            await using var hiddenQuestion = new NpgsqlCommand($"""
                SELECT NOT {TranscriptVisibility.ToolSql("question")}
                FROM tool_executions question WHERE question.id=@question;
                """, connection, transaction);
            hiddenQuestion.Parameters.AddWithValue("question", answered);
            if (await hiddenQuestion.ExecuteScalarAsync(cancellationToken) is true)
                return new(ConversationTurnAdmissionStatus.StaleQuestion);
        }
        // Due internal wakes have priority over user/channel queues, but remain
        // invisible to those queue surfaces. The shared conversation row lock
        // makes this check serialize with wake-run admission.
        await using (var dueWake = new NpgsqlCommand(goal is null ? DueWakeSql : DueBesideFollowUpSql, connection, transaction))
        {
            dueWake.Parameters.AddWithValue("conversation_id", conversationId);
            dueWake.Parameters.AddWithValue("owner_user_id", ownerUserId);
            if ((bool)(await dueWake.ExecuteScalarAsync(cancellationToken))!)
                return new(ConversationTurnAdmissionStatus.WakePending);
        }

        // A channel turn admits only its own event's files; any other turn only files staged in the web composer.
        var attachmentSource = channelSourceEventId is null ? AttachmentProvenance.WebStaged : "source_channel_event_id=@source_event";
        if (attachments.Length > 0)
        {
            var attachmentSql = $"""
                SELECT byte_length
                FROM message_attachments
                WHERE owner_user_id=@owner_user_id
                  AND conversation_id=@conversation_id
                  AND message_id IS NULL
                  AND {attachmentSource}
                  AND id = ANY(@attachment_ids)
                FOR UPDATE;
                """;
            await using var command = new NpgsqlCommand(attachmentSql, connection, transaction);
            command.Parameters.Add("source_event", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)channelSourceEventId ?? DBNull.Value;
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("attachment_ids", attachments);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var found = 0;
            long totalBytes = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                found++;
                totalBytes = checked(totalBytes + reader.GetInt64(0));
            }
            if (found != attachments.Length || totalBytes > AttachmentLimits.MaxTurnBytes)
                return new(ConversationTurnAdmissionStatus.AttachmentConflict);
        }

        if (await SkillStore.UnattachableAsync(connection, transaction, ownerUserId, skills, cancellationToken) is { } unavailable)
            return new(ConversationTurnAdmissionStatus.SkillConflict, UnavailableSkills: unavailable);

        var runId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        // Only the question this turn answers ends; any other stays open (PendingUserQuestionStore).
        if (expectedQuestionId is not null)
            _ = await PendingUserQuestionStore.ClearAsync(
                connection, transaction, ownerUserId, conversationId, expectedQuestionId, cancellationToken);
        await using (var run = new NpgsqlCommand(runSql, connection, transaction))
        {
            run.Parameters.AddWithValue("id", runId);
            run.Parameters.AddWithValue("owner_user_id", ownerUserId);
            run.Parameters.AddWithValue("conversation_id", conversationId);
            run.Parameters.Add("request_id", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)requestId ?? DBNull.Value;
            run.Parameters.AddWithValue("content", content);
            run.Parameters.Add("skills", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid).Value = skills;
            run.Parameters.Add("question_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)expectedQuestionId ?? DBNull.Value;
            run.Parameters.Add("resume_run_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)resumeRunId ?? DBNull.Value;
            run.Parameters.AddWithValue("scope_id", executionScopeId);
            await run.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var message = new NpgsqlCommand(messageSql, connection, transaction))
        {
            message.Parameters.AddWithValue("id", messageId);
            message.Parameters.AddWithValue("owner_user_id", ownerUserId);
            message.Parameters.AddWithValue("conversation_id", conversationId);
            message.Parameters.AddWithValue("run_id", runId);
            message.Parameters.AddWithValue("content", content);
            await message.ExecuteNonQueryAsync(cancellationToken);
        }
        if (goal is not null)
            await ConversationGoals.StartAsync(connection, transaction, ownerUserId, conversationId, runId, goal, told: true, cancellationToken);
        if (attachments.Length > 0)
        {
            var attachSql = $"""
                UPDATE message_attachments attachment
                SET message_id=@message_id, ordinal=ordered.ordinal - 1,
                    attached_at=clock_timestamp()
                FROM unnest(@attachment_ids::uuid[]) WITH ORDINALITY ordered(id, ordinal)
                WHERE attachment.id=ordered.id
                  AND attachment.owner_user_id=@owner_user_id
                  AND attachment.conversation_id=@conversation_id
                  AND attachment.message_id IS NULL
                  AND {attachmentSource};
                """;
            await using var attach = new NpgsqlCommand(attachSql, connection, transaction);
            attach.Parameters.Add("source_event", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)channelSourceEventId ?? DBNull.Value;
            attach.Parameters.AddWithValue("message_id", messageId);
            attach.Parameters.AddWithValue("owner_user_id", ownerUserId);
            attach.Parameters.AddWithValue("conversation_id", conversationId);
            attach.Parameters.AddWithValue("attachment_ids", attachments);
            if (await attach.ExecuteNonQueryAsync(cancellationToken) != attachments.Length)
                return new(ConversationTurnAdmissionStatus.AttachmentConflict);
        }
        if (await SkillStore.AttachAsync(connection, transaction, messageId, skills, cancellationToken) != skills.Length)
            return new(ConversationTurnAdmissionStatus.SkillConflict);
        if (pendingRewind is not null)
            await _pendingRewinds.MarkAppliedAsync(connection, transaction, pendingRewind.RewindId, runId, cancellationToken);
        return new(ConversationTurnAdmissionStatus.Admitted, conversationId, messageId, runId);
    }

    private static async Task<Guid[]> ReadAttachmentIdsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, Guid messageId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id FROM message_attachments
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND message_id=@message
            ORDER BY ordinal;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("message", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetGuid(0));
        return result.ToArray();
    }
}
