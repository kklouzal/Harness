using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

internal sealed class ChannelTransportWakeSignal : CoalescingWakeSignal;

internal sealed class ChannelInboxWakeSignal : CoalescingWakeSignal;

internal sealed class ChannelTypingWakeSignal : CoalescingWakeSignal;

internal sealed record ChannelInboundReceipt(
    Guid Id,
    Guid OwnerUserId,
    Guid AccountId,
    string EventKey,
    string Kind,
    string ConversationKind,
    ChannelNativeAddress Address,
    string NativeUserId,
    string? NativeUserDisplayName,
    string NativeMessageId,
    string? NativeGroupId,
    string? Content,
    DateTime? OccurredAt,
    string ChannelMode,
    ChannelNativeReply? RepliedTo,
    IReadOnlyList<ChannelMentionTarget> Mentions,
    IReadOnlyList<ChannelAttachmentReference> Attachments,
    int AttemptCount,
    int TurnRevision,
    Guid? QuestionId = null,
    long SourceMutationRevision = 0,
    bool AttachmentCleanupPending = false,
    string? CommandName = null,
    string? NativeUserName = null,
    Guid? BindingId = null,
    long? RouteGeneration = null,
    long? ConnectionGeneration = null,
    bool LineageCurrent = false,
    bool SidechatEnabled = false,
    bool? VoiceOthersSpeaking = null,
    int? VoiceSpeechMilliseconds = null,
    bool RecordedModelWake = false,
    Guid? RecordedConversationId = null,
    Guid? VoiceUnstartedOutboxId = null,
    // Read only at admission, under the source lock: the voice transcript's emphasis markup (SpeechEmphasisMarkup).
    string? ContentMarkup = null)
{
    /// <summary>The message text the model and the transcript get: the emphasis markup of a voice utterance, when it has
    /// one, otherwise the plain content every classifier reads.</summary>
    internal string? ModelContent => ContentMarkup ?? Content;
}

// The canonical user text of an inbound channel message: the sender prefix of a
// multi-user channel (ChannelSenderLabel) first, then a native reply's quoted target
// naming its author (ChannelReplyLabel). Turn admission, edits and boundary steering share
// it. senderLabel and replyLabel are the event's stored decisions: senderLabel null means
// projected before labels existed (no prefix); replyLabel null on a reply means projected
// before reply names existed (the earlier header), so admission and steering decide both
// before projecting a new event. A labelled projection neutralizes prefix-like text inside the
// message and its quoted reply (ChannelSenderLabel.Neutralize): only its own prefix remains.
internal static class ChannelInboundContent
{
    internal static string Project(string content, string? senderLabel, string? replyMessageId, string? replyUserId,
        string? replyContent, string? replyLabel)
    {
        var labelled = !string.IsNullOrEmpty(senderLabel);
        var prefix = labelled ? ChannelSenderLabel.Prefix(senderLabel!) : "";
        if (labelled)
        {
            content = ChannelSenderLabel.Neutralize(content);
            if (replyContent is not null) replyContent = ChannelSenderLabel.Neutralize(replyContent);
        }
        if (replyMessageId is null) return prefix + content;
        var header = ChannelReplyLabel.Header(replyLabel, replyMessageId, replyUserId);
        return replyContent is { } repliedContent
            ? $"{prefix}[{header}]\n{repliedContent}\n\n{content}"
            : $"{prefix}[{header}{Unavailable}{content}";
    }

    private const string Unavailable = "; quoted content unavailable]\n\n";

    /// <summary>The parts of a projected reply; null when the text is none. Without the quoted message as the channel sent it, nobody can
    /// tell where it ends: then <c>Own</c>, the author's words with their prefix, is null.</summary>
    internal static (string? Quoted, string? Own)? Reply(string text, string? replyContent)
    {
        var prefix = ChannelSenderLabel.PrefixLength(text);
        if (!ChannelReplyLabel.Starts(text.AsSpan(prefix)) || text.IndexOf('\n') is not (> 0 and var line)) return null;
        if (text.AsSpan(0, Math.Min(text.Length, line + 2)).EndsWith(Unavailable)) return (null, text[..prefix] + text[(line + 2)..]);
        foreach (var quoted in replyContent is null ? [] : new[] { replyContent, ChannelSenderLabel.Neutralize(replyContent) })
            if (text.AsSpan(line + 1).StartsWith(quoted + "\n\n")) return (quoted, text[..prefix] + text[(line + quoted.Length + 3)..]);
        return (null, null);
    }
}

internal sealed record ChannelSteeringTarget(Guid RunId, Guid BindingId);

internal sealed class ChannelInboxStore(
    IConfiguration configuration,
    ChannelInboxWakeSignal wakeSignal,
    ChannelTransportWakeSignal outboxWakeSignal)
{
    internal const string VoiceOverlapSchemaSql = """
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS voice_others_speaking boolean;
        """;

    // The exact first delivery whose local bridge was still waiting to submit any audio when it emitted this receipt.
    internal const string VoiceUnstartedOutboxSchemaSql = """
        ALTER TABLE channel_inbound_events ADD COLUMN voice_unstarted_outbox_id uuid
            CONSTRAINT channel_inbound_events_voice_unstarted_outbox_check
            CHECK (voice_unstarted_outbox_id IS NULL OR (channel_mode='voice' AND voice_unstarted_outbox_id <> '00000000-0000-0000-0000-000000000000'));
        -- Only the original capture can attest a quiet wait. In particular a pre-54 archived event
        -- cannot acquire this evidence later. An edit or a prune may remove it and retires its score.
        CREATE FUNCTION harness_retire_voice_playback_evidence() RETURNS trigger LANGUAGE plpgsql AS $evidence$
        BEGIN
            IF NEW.voice_unstarted_outbox_id IS NOT NULL THEN
                RAISE EXCEPTION 'only the original voice capture can attest unstarted playback' USING ERRCODE='23514';
            END IF;
            DELETE FROM channel_sidechat_scores WHERE event_id=NEW.id AND owner_user_id=NEW.owner_user_id;
            RETURN NULL;
        END $evidence$;
        CREATE TRIGGER channel_inbound_events_retire_playback_evidence AFTER UPDATE OF voice_unstarted_outbox_id
            ON channel_inbound_events FOR EACH ROW
            WHEN (NEW.voice_unstarted_outbox_id IS DISTINCT FROM OLD.voice_unstarted_outbox_id)
            EXECUTE FUNCTION harness_retire_voice_playback_evidence();
        """;

    internal const string VoiceSpeechSchemaSql = """
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS voice_speech_milliseconds integer
            CONSTRAINT channel_inbound_events_voice_speech_milliseconds_check
            CHECK (voice_speech_milliseconds IS NULL OR (channel_mode='voice' AND voice_speech_milliseconds BETWEEN 0 AND 60000));
        """;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly OwnerRotation _rotation = new();

    internal async Task ReceiveAsync(
        ChannelAccountContext account,
        ChannelInboundEnvelope input,
        CancellationToken cancellationToken)
    {
        input = ChannelInboundContract.Validate(input);
        const string sql = """
            INSERT INTO channel_inbound_events (
                id, owner_user_id, account_id, event_key, kind, conversation_kind,
                native_scope_id, native_conversation_id, native_thread_id,
                native_user_id, native_user_display_name, native_message_id,
                native_group_id, content, occurred_at, channel_mode,
                native_reply_message_id, native_reply_user_id,
                native_reply_occurred_at, native_reply_content, native_reply_user_display_name,
                native_mentions, native_attachments, question_id, command_name, native_user_name,
                native_reply_user_name, binding_id, route_generation, connection_generation, status, disposition,
                voice_others_speaking, voice_speech_milliseconds, voice_unstarted_outbox_id, content_markup)
            VALUES (
                @id, @owner_user_id, @account_id, @event_key, @kind,
                @conversation_kind, @scope_id, @conversation_id, @thread_id,
                @user_id, @user_display_name, @message_id, @group_id, @content,
                @occurred_at, @channel_mode, @reply_message_id, @reply_user_id,
                @reply_occurred_at, @reply_content, @reply_user_display_name, @mentions, @attachments,
                @question_id, @command_name, @user_name, @reply_user_name,
                @binding_id, @route_generation, @connection_generation, @status, @disposition,
                @voice_others_speaking, @voice_speech_milliseconds, @voice_unstarted_outbox_id, @content_markup);
            """;
        var admitted = await ChannelRouteAdmission.AdmitAsync(_connectionString,
            new(account, input.EventKey, input.ConversationKind, input.Address, input.NativeUserId,
                input.NativeMessageId, input.ChannelMode, input.OccurredAt),
            async (connection, transaction, id, lineage, authorized) =>
            {
                // Refused now, so it never waits to be re-evaluated: only who spoke here stays, which names a voice
                // speaker later (ChannelKnownNames). Nothing the speaker sent is kept for the route's owner.
                var kept = authorized ? input : input with
                {
                    Content = null,
                    ContentMarkup = null,
                    RepliedTo = null,
                    Mentions = [],
                    Attachments = [],
                    QuestionId = null,
                    VoiceOthersSpeaking = null,
                    VoiceSpeechMilliseconds = null,
                    VoiceUnstartedOutboxId = null,
                };
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("status", authorized ? "received" : "ignored");
                AddNullableText(command, "disposition", authorized ? null : "not_authorized");
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("owner_user_id", lineage.OwnerUserId);
                command.Parameters.AddWithValue("binding_id", lineage.BindingId);
                command.Parameters.AddWithValue("route_generation", lineage.RouteGeneration);
                command.Parameters.AddWithValue("connection_generation", lineage.ConnectionGeneration);
                command.Parameters.AddWithValue("account_id", account.Id);
                command.Parameters.AddWithValue("event_key", kept.EventKey);
                command.Parameters.AddWithValue("kind", kept.Kind);
                AddNullableText(command, "command_name", kept.CommandName);
                command.Parameters.Add("question_id", NpgsqlDbType.Uuid).Value = (object?)kept.QuestionId ?? DBNull.Value;
                command.Parameters.AddWithValue("conversation_kind", kept.ConversationKind);
                AddNullableText(command, "scope_id", kept.Address.ScopeId);
                command.Parameters.AddWithValue("conversation_id", kept.Address.ConversationId);
                AddNullableText(command, "thread_id", kept.Address.ThreadId);
                command.Parameters.AddWithValue("user_id", kept.NativeUserId);
                AddNullableText(command, "user_display_name", kept.NativeUserDisplayName);
                AddNullableText(command, "user_name", kept.NativeUserName);
                command.Parameters.AddWithValue("message_id", kept.NativeMessageId);
                AddNullableText(command, "group_id", kept.NativeGroupId);
                AddNullableText(command, "content", kept.Content);
                AddNullableText(command, "content_markup", kept.ContentMarkup);
                command.Parameters.Add("occurred_at", NpgsqlDbType.TimestampTz).Value =
                    (object?)kept.OccurredAt ?? DBNull.Value;
                command.Parameters.AddWithValue("channel_mode", kept.ChannelMode);
                command.Parameters.Add("voice_others_speaking", NpgsqlDbType.Boolean).Value =
                    (object?)kept.VoiceOthersSpeaking ?? DBNull.Value;
                command.Parameters.Add("voice_speech_milliseconds", NpgsqlDbType.Integer).Value =
                    (object?)kept.VoiceSpeechMilliseconds ?? DBNull.Value;
                command.Parameters.Add("voice_unstarted_outbox_id", NpgsqlDbType.Uuid).Value =
                    (object?)kept.VoiceUnstartedOutboxId ?? DBNull.Value;
                AddNullableText(command, "reply_message_id", kept.RepliedTo?.NativeMessageId);
                AddNullableText(command, "reply_user_id", kept.RepliedTo?.NativeUserId);
                command.Parameters.Add("reply_occurred_at", NpgsqlDbType.TimestampTz).Value =
                    (object?)kept.RepliedTo?.OccurredAt ?? DBNull.Value;
                AddNullableText(command, "reply_content", kept.RepliedTo?.Content);
                AddNullableText(command, "reply_user_display_name", kept.RepliedTo?.NativeUserDisplayName);
                AddNullableText(command, "reply_user_name", kept.RepliedTo?.NativeUserName);
                command.Parameters.Add("mentions", NpgsqlDbType.Jsonb).Value =
                    JsonSerializer.Serialize(kept.Mentions);
                command.Parameters.Add("attachments", NpgsqlDbType.Jsonb).Value =
                    JsonSerializer.Serialize(kept.Attachments);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }, cancellationToken);
        if (admitted is not null) wakeSignal.Signal();
    }

    // An earlier message of the same address as inbound event `current` still waits:
    // messages of one address are taken in FIFO order.
    internal const string EarlierMessageWaitingSql = """
        EXISTS (
            SELECT 1
            FROM channel_inbound_events earlier
            WHERE earlier.owner_user_id=current.owner_user_id
              AND earlier.account_id=current.account_id
              AND earlier.kind='message'
              AND earlier.native_scope_id IS NOT DISTINCT FROM current.native_scope_id
              AND earlier.native_conversation_id=current.native_conversation_id
              AND earlier.native_thread_id IS NOT DISTINCT FROM current.native_thread_id
              AND earlier.status IN ('received','processing')
              AND (earlier.created_at, earlier.id)
                  < (current.created_at, current.id))
        """;

    // An answer to an MCP request for input presented at the address is taken out of
    // that order (ChannelMcpElicitations.AnswerBypassesQueueSql).
    private const string ClaimedColumnsSql = $"""
            e.id, e.owner_user_id, e.account_id, e.event_key, e.kind,
            e.conversation_kind, e.native_scope_id,
            e.native_conversation_id, e.native_thread_id,
            e.native_user_id, e.native_user_display_name,
            e.native_message_id, e.native_group_id, e.content,
            e.occurred_at, e.channel_mode,
            e.native_reply_message_id, e.native_reply_user_id,
            e.native_reply_occurred_at, e.native_reply_content,
            e.native_mentions::text, e.native_attachments::text,
            e.attempt_count, e.turn_revision, e.question_id, e.source_mutation_revision,candidate.attachment_cleanup_pending,
            e.command_name, e.native_reply_user_display_name, e.native_user_name,
            e.native_reply_user_name, e.binding_id, e.route_generation, e.connection_generation,
            harness_channel_lineage_current(e.binding_id, e.route_generation, e.connection_generation),
            EXISTS (SELECT 1 FROM channel_bindings b WHERE b.id=e.binding_id AND b.sidechat_enabled AND b.multi_user AND b.require_agent_name),
            e.voice_others_speaking, e.voice_speech_milliseconds, {ChannelReplyAdmission.WaitingForModelSql}, e.conversation_id, e.voice_unstarted_outbox_id
            """;

    private const string ClaimSql = $"""
            WITH candidate AS (
                SELECT current.id,COALESCE(current.disposition='attachment_cleanup_pending',FALSE) AS attachment_cleanup_pending
                FROM channel_inbound_events current
                WHERE current.owner_user_id = @owner
                  AND current.available_at <= clock_timestamp()
                  AND (current.status = 'received'
                       OR current.status = 'processing'
                          AND current.lease_until < clock_timestamp())
                  AND (current.kind <> 'message' OR NOT {EarlierMessageWaitingSql}
                       OR {ChannelMcpElicitations.AnswerBypassesQueueSql})
                ORDER BY current.available_at, current.created_at, current.id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE channel_inbound_events e
            SET status = 'processing',
                attempt_count = attempt_count + 1,
                lease_until = clock_timestamp() + interval '2 minutes',
                updated_at = clock_timestamp()
            FROM candidate
            WHERE e.id = candidate.id
            RETURNING {ClaimedColumnsSql};
            """;

    // Input of an owner who can no longer start work, whose lineage has ended: the worker settles it and any
    // files staged for it, and nothing else about that owner's work moves. No per-address order is needed.
    private const string ClaimFencedSql = $"""
            WITH candidate AS (
                SELECT current.id,COALESCE(current.disposition='attachment_cleanup_pending',FALSE) AS attachment_cleanup_pending
                FROM channel_inbound_events current
                WHERE current.owner_user_id = @owner
                  AND (current.status = 'received'
                       OR current.status = 'processing' AND current.lease_until < clock_timestamp())
                  AND NOT harness_channel_lineage_current(current.binding_id, current.route_generation, current.connection_generation)
                ORDER BY current.available_at, current.created_at, current.id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE channel_inbound_events e
            SET status = 'processing',
                attempt_count = attempt_count + 1,
                lease_until = clock_timestamp() + interval '2 minutes',
                updated_at = clock_timestamp()
            FROM candidate
            WHERE e.id = candidate.id
            RETURNING {ClaimedColumnsSql};
            """;

    internal Task<ChannelInboundReceipt?> ClaimAsync(CancellationToken cancellationToken) =>
        _rotation.ClaimAsync(_connectionString, owner => ClaimAsync(owner, cancellationToken), cancellationToken);

    /// <summary>The next fenced input of an owner who cannot start work, or null. Costs one read when there are none.</summary>
    internal async Task<ChannelInboundReceipt?> ClaimFencedAsync(CancellationToken cancellationToken)
    {
        foreach (var owner in await ChannelOwners.IneligibleAsync(_connectionString, cancellationToken))
            if (await ClaimAsync(owner, cancellationToken, ClaimFencedSql) is { } receipt)
                return receipt;
        return null;
    }

    // Prepared, as the outbox's poll statements are: an idle pass claims for every channel owner every two seconds, and
    // planning the claim (1.3 ms) costs about twenty times running it.
    private async Task<ChannelInboundReceipt?> ClaimAsync(Guid owner, CancellationToken cancellationToken, string sql = ClaimSql)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        await command.PrepareAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5),
            new(reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)),
            reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetString(11), reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetDateTime(14), reader.GetString(15),
            reader.IsDBNull(16) ? null : new ChannelNativeReply(
                reader.GetString(16), reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetDateTime(18),
                reader.IsDBNull(19) ? null : reader.GetString(19),
                reader.IsDBNull(28) ? null : reader.GetString(28),
                reader.IsDBNull(30) ? null : reader.GetString(30)),
            DeserializeList<ChannelMentionTarget>(reader.GetString(20)),
            DeserializeList<ChannelAttachmentReference>(reader.GetString(21)),
            reader.GetInt32(22), reader.GetInt32(23), reader.IsDBNull(24) ? null : reader.GetGuid(24),
            reader.GetInt64(25), reader.GetBoolean(26), reader.IsDBNull(27) ? null : reader.GetString(27),
            reader.IsDBNull(29) ? null : reader.GetString(29),
            reader.IsDBNull(31) ? null : reader.GetGuid(31),
            reader.IsDBNull(32) ? null : reader.GetInt64(32),
            reader.IsDBNull(33) ? null : reader.GetInt64(33),
            reader.GetBoolean(34), reader.GetBoolean(35), reader.IsDBNull(36) ? null : reader.GetBoolean(36),
            reader.IsDBNull(37) ? null : reader.GetInt32(37), reader.GetBoolean(38), reader.IsDBNull(39) ? null : reader.GetGuid(39),
            reader.IsDBNull(40) ? null : reader.GetGuid(40));
    }

    internal async Task<bool> FinishAsync(
        ChannelInboundReceipt receipt,
        string status,
        string disposition,
        string? error,
        CancellationToken cancellationToken,
        string? dispositionDetail = null)
    {
        const string sql = """
            UPDATE channel_inbound_events
            SET status = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @status ELSE 'received' END,
                disposition = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @disposition
                    WHEN disposition='attachment_cleanup_pending' THEN disposition ELSE 'source_changed' END,
                error = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @error
                    WHEN disposition='attachment_cleanup_pending' THEN error ELSE NULL END,
                disposition_detail = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @detail END,
                available_at = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN available_at ELSE clock_timestamp() END,
                lease_until = NULL, updated_at = clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='processing'
              AND attempt_count=@attempt
            RETURNING status=@status;
            """;
        object? applied;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            AddReceiptParameters(command, receipt);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("disposition", disposition);
            AddNullableText(command, "error", error is null ? null : Bound(error, 1_000));
            AddNullableText(command, "detail", dispositionDetail);
            applied = await command.ExecuteScalarAsync(cancellationToken);
        }
        if (applied is not null) wakeSignal.Signal();
        return applied is true;
    }

    internal async Task<bool> FinishWithResponseAsync(
        ChannelInboundReceipt receipt,
        string status,
        string disposition,
        string content,
        CancellationToken cancellationToken,
        ChannelMessagePresentation? presentation = null)
    {
        bool? applied;
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, receipt.OwnerUserId, cancellationToken))
        {
            applied = await FinishWithResponseAsync(ownerDb.Connection, ownerDb.Transaction, receipt, status, disposition, content, presentation, cancellationToken);
            await ownerDb.Transaction.CommitAsync(cancellationToken);
        }
        SignalFinished(applied);
        return applied is true;
    }

    /// <summary>
    /// <see cref="FinishWithResponseAsync(ChannelInboundReceipt, string, string, string, CancellationToken, ChannelMessagePresentation?)"/>
    /// in the caller's transaction, without the wake-ups (<see cref="SignalFinished"/> after its
    /// commit). True: finished with the reply enqueued; false: the source changed meanwhile, so the
    /// event was requeued instead; null: this claim no longer holds the event.
    /// </summary>
    internal static async Task<bool?> FinishWithResponseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt,
        string status,
        string disposition,
        string content,
        ChannelMessagePresentation? presentation,
        CancellationToken cancellationToken)
    {
        // Without a presentation the outbox projects one before sending.
        const string sql = """
            WITH finished AS (
                UPDATE channel_inbound_events
                SET status = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @status ELSE 'received' END,
                    disposition = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @disposition
                        WHEN disposition='attachment_cleanup_pending' THEN disposition ELSE 'source_changed' END,
                    error = CASE WHEN (turn_revision<>@revision OR source_mutation_revision<>@source_revision)
                        AND disposition='attachment_cleanup_pending' THEN error ELSE NULL END,
                    available_at = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN available_at ELSE clock_timestamp() END,
                    lease_until = NULL, updated_at = clock_timestamp()
                WHERE id=@id AND owner_user_id=@owner AND status='processing'
                  AND attempt_count=@attempt
                RETURNING id, owner_user_id, account_id, conversation_kind,
                          native_scope_id, native_conversation_id, native_thread_id,
                          native_user_id, native_group_id, status
            ), response AS (
            INSERT INTO channel_outbox (
                id, owner_user_id, account_id, source_event_id, conversation_kind,
                native_scope_id, native_conversation_id, native_thread_id,
                native_target_user_id, native_group_id, content,
                presentation, presentation_pending)
            SELECT gen_random_uuid(), owner_user_id, account_id, id, conversation_kind,
                   native_scope_id, native_conversation_id, native_thread_id,
                   CASE WHEN conversation_kind='direct' THEN native_user_id ELSE NULL END,
                   native_group_id, @content, @presentation, @presentation IS NULL
            FROM finished
            WHERE status=@status
            ON CONFLICT DO NOTHING
            RETURNING id
            )
            SELECT status=@status FROM finished;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddReceiptParameters(command, receipt);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("disposition", disposition);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.Add("presentation", NpgsqlDbType.Jsonb).Value = presentation is null
            ? DBNull.Value : ChannelOutboxStore.SerializePresentation(presentation);
        return await command.ExecuteScalarAsync(cancellationToken) as bool?;
    }

    internal void SignalFinished(bool? applied)
    {
        if (applied is not null) wakeSignal.Signal();
        if (applied is true) outboxWakeSignal.Signal();
    }

    // steering: the active run that may take this waiting message at a tool-group
    // boundary (RunSteeringStore); recomputed, or cleared, at every attempt. dispositionDetail: why a message
    // that waits to be answered addresses the agent. An accepted model wake survives unrelated retries, and what a message
    // waits for survives a retry after a storage failure: it was read before (ChannelQuestions.FollowsCardAsync).
    internal async Task RequeueAsync(
        ChannelInboundReceipt receipt,
        TimeSpan delay,
        string disposition,
        CancellationToken cancellationToken,
        ChannelSteeringTarget? steering = null,
        string? dispositionDetail = null,
        Guid? dispositionConversation = null)
    {
        const string sql = """
            UPDATE channel_inbound_events
            SET status = 'received',
                disposition = CASE WHEN disposition='attachment_cleanup_pending' THEN disposition
                    WHEN turn_revision=@revision AND source_mutation_revision=@source_revision
                    THEN CASE WHEN @keep_model_wake OR @disposition='storage_retry' AND disposition IS NOT NULL
                        THEN disposition ELSE @disposition END ELSE 'source_changed' END,
                available_at = clock_timestamp() + CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @delay ELSE interval '0' END,
                steering_run_id = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @steering_run END,
                steering_binding_id = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision THEN @steering_binding END,
                disposition_detail = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision
                    THEN CASE WHEN @keep_model_wake THEN disposition_detail ELSE @detail END END,
                conversation_id = CASE WHEN turn_revision=@revision AND source_mutation_revision=@source_revision
                    AND @detail='model' AND @conversation IS NOT NULL THEN @conversation ELSE conversation_id END,
                lease_until = NULL, updated_at = clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='processing'
              AND attempt_count=@attempt;
            """;
        int changed;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            AddReceiptParameters(command, receipt);
            command.Parameters.AddWithValue("disposition", disposition);
            command.Parameters.AddWithValue("delay", delay);
            command.Parameters.Add("steering_run", NpgsqlDbType.Uuid).Value = (object?)steering?.RunId ?? DBNull.Value;
            command.Parameters.Add("steering_binding", NpgsqlDbType.Uuid).Value = (object?)steering?.BindingId ?? DBNull.Value;
            command.Parameters.Add("detail", NpgsqlDbType.Text).Value = (object?)dispositionDetail ?? DBNull.Value;
            command.Parameters.Add("conversation", NpgsqlDbType.Uuid).Value = (object?)dispositionConversation ?? DBNull.Value;
            command.Parameters.AddWithValue("keep_model_wake", receipt.RecordedModelWake && dispositionDetail is null);
            changed = await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (changed == 1) wakeSignal.Signal();
    }

    internal async Task RecordAttachmentCleanupFailureAsync(ChannelInboundReceipt receipt, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_inbound_events SET disposition='attachment_cleanup_pending',
                error='Managed attachment retirement could not be confirmed. The processing claim remains retained for lease recovery; inspect its staged copies and retirement receipts before retrying.',
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='processing' AND attempt_count=@attempt
                AND turn_revision=@revision AND source_mutation_revision=@source_revision;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        AddReceiptParameters(command, receipt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // NULL generation is retained only for historical channel-discard receipts.
    // The caller's durable marker supplies the conservative legacy containment;
    // independent user deletion/abandonment must not block an inbound payload.
    internal const string PendingAttachmentCleanupSql = """
            SELECT EXISTS(SELECT 1 FROM channel_inbound_events source
                WHERE source.id=@id AND source.owner_user_id=@owner AND source.account_id=@account
                    AND source.status='processing' AND source.attempt_count=@attempt
                    AND source.turn_revision=@revision AND source.source_mutation_revision=@source_revision
                    AND source.disposition='attachment_cleanup_pending'
                    AND EXISTS(SELECT 1 FROM managed_attachment_retirements retirement
                        WHERE retirement.owner_user_id=source.owner_user_id AND retirement.source_channel_event_id=source.id
                            AND retirement.completed_at IS NULL AND retirement.reason='channel_discarded'
                            AND (retirement.channel_source_mutation_revision=@source_revision
                                OR retirement.channel_source_mutation_revision IS NULL)));
            """;
    internal async Task<bool> HasPendingCurrentAttachmentCleanupAsync(ChannelInboundReceipt receipt, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(PendingAttachmentCleanupSql, connection);
        AddReceiptParameters(command, receipt);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static void AddReceiptParameters(NpgsqlCommand command, ChannelInboundReceipt receipt)
    {
        command.Parameters.AddWithValue("id", receipt.Id);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("attempt", receipt.AttemptCount);
        command.Parameters.AddWithValue("revision", receipt.TurnRevision);
        command.Parameters.AddWithValue("source_revision", receipt.SourceMutationRevision);
    }

    internal string ConnectionString => _connectionString;

    internal static void AddNullableText(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Text).Value = (object?)value ?? DBNull.Value;

    internal static string Bound(string value, int maximum) =>
        TextBounds.Truncate(value, maximum);

    private static IReadOnlyList<T> DeserializeList<T>(string json) =>
        JsonSerializer.Deserialize<List<T>>(json)
        ?? throw new ChannelProtocolException(
            "Stored channel metadata could not be decoded.");
}

internal sealed class ChannelInboxAttachmentCleanupException(Exception failure)
    : Exception("Channel attachment cleanup remains unconfirmed; its processing claim was not completed.", failure);

internal sealed class ChannelInboxWorker(
    ChannelInboxStore store,
    ChannelSubconversationRouter subconversationRouter,
    ChannelCommandService commandService,
    ChannelAttachmentIngressService attachmentIngress,
    ConversationTurnAdmissionService turnAdmission,
    RunWorkerWakeSignal runWakeSignal,
    AssistantDeltaBroadcaster broadcaster,
    ChannelInboxWakeSignal wakeSignal,
    ChannelTypingWakeSignal typingWakeSignal,
    ChannelActivityWakeSignal activityWakeSignal,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelInboxWorker> logger,
    ProviderPluginDescriptorCatalog? providerPlugins = null,
    McpElicitationService? mcpElicitations = null,
    RunCancellationCoordinator? runCancellation = null,
    ChannelVoiceActivityWakeSignal? voiceActivityWakeSignal = null,
    ChannelVoiceActivityLog? voiceActivity = null,
    DeviceConfirmationService? deviceConfirmations = null,
    ChannelChatterNotifier? chatter = null,
    ChannelReplyAdmission? replyAdmission = null,
    ChannelMcpElicitationCardWakeSignal? questionCards = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ChannelInboundReceipt? receipt;
                try { receipt = await store.ClaimAsync(stoppingToken) ?? await store.ClaimFencedAsync(stoppingToken); }
                catch (Exception exception) when (
                    exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Channel inbox claim failed; retrying");
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }
                if (receipt is null)
                {
                    await wakeSignal.WaitAsync(wakeSignal.Idle(TimeSpan.FromSeconds(2)), stoppingToken);
                    continue;
                }
                // A message naming a command may run template shell interpolation for up
                // to its time budget, and a long-running control command (/btw) calls its
                // provider. Both run beside this loop (bounded), so controls such as /stop
                // and other routes are not held behind them; a route stays ordered because
                // the processing claim blocks later messages there.
                if (receipt.Kind == "message" && receipt.ChannelMode == "text"
                    && CommandNames.TryParseInvocation(receipt.Content, out _, out _)
                    || receipt.Kind == "command" && receipt.CommandName is { } commandName
                    && commandService.IsLongRunning(commandName))
                {
                    if (_commandMessages.Wait(0))
                    {
                        var claimed = receipt;
                        Track(Task.Run(async () =>
                        {
                            try { await ProcessCurrentAsync(claimed, stoppingToken); }
                            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                            {
                                if (logger.IsEnabled(LogLevel.Error))
                                    logger.LogError(exception,
                                        "Channel inbound event {EventId} failed outside its receipt; its lease will recover it",
                                        claimed.Id);
                            }
                            finally { _commandMessages.Release(); }
                        }, CancellationToken.None));
                    }
                    else await RequeueClaimedAsync(receipt, "waiting_for_command_capacity", stoppingToken);
                    continue;
                }
                await ProcessCurrentAsync(receipt, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            Task[] pending;
            lock (_commandTasks) pending = [.. _commandTasks];
            foreach (var task in pending)
            {
                try { await task; }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            }
        }
    }

    internal const int MaximumConcurrentCommandMessages = 2;
    private readonly SemaphoreSlim _commandMessages = new(MaximumConcurrentCommandMessages, MaximumConcurrentCommandMessages);
    private readonly List<Task> _commandTasks = [];

    private void Track(Task task)
    {
        lock (_commandTasks) _commandTasks.Add(task);
        _ = task.ContinueWith(completed =>
        {
            lock (_commandTasks) _commandTasks.Remove(completed);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RequeueClaimedAsync(ChannelInboundReceipt receipt, string reason, CancellationToken stoppingToken)
    {
        try { await store.RequeueAsync(receipt, TimeSpan.FromSeconds(1), reason, stoppingToken); }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            // The processing lease recovers the event if the database is down.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Channel inbound event {EventId} could not be requeued; its lease will recover it", receipt.Id);
        }
    }

    private async Task ProcessCurrentAsync(ChannelInboundReceipt receipt, CancellationToken stoppingToken)
    {
        try { await ProcessAsync(receipt, stoppingToken); }
        catch (ChannelInboxAttachmentCleanupException exception) when (!stoppingToken.IsCancellationRequested)
        {
            await RecordCleanupFailureAsync(receipt, exception, stoppingToken);
        }
        catch (Exception exception) when (
            exception is NpgsqlException or TimeoutException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Channel inbound event {EventId} hit a transient storage failure",
                    receipt.Id);
            try
            {
                await store.RequeueAsync(receipt, TimeSpan.FromSeconds(2),
                    "storage_retry", stoppingToken);
            }
            catch (Exception requeueException) when (
                requeueException is NpgsqlException or TimeoutException)
            {
                // The lease is the final recovery boundary if the database is down.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(requeueException,
                        "Channel inbound event {EventId} could not be requeued; its lease will recover it",
                        receipt.Id);
            }
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Channel inbound event {EventId} failed", receipt.Id);
            try
            {
                await DiscardAttachmentsAsync(receipt, stoppingToken, exception);
                await store.FinishAsync(receipt, "failed", "processing_error", exception.Message, stoppingToken);
            }
            catch (ChannelInboxAttachmentCleanupException cleanup)
            {
                await RecordCleanupFailureAsync(receipt, cleanup, stoppingToken);
            }
            catch (Exception persistence) when (persistence is NpgsqlException or TimeoutException)
            {
                // Left to its lease too: escaping here would end the worker, and with it the server.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(persistence,
                        "The failure of channel inbound event {EventId} could not be recorded; its lease will recover it",
                        receipt.Id);
            }
        }
    }

    // An ignored event leaves no turn, so a voice utterance that went unanswered is otherwise
    // invisible: say why, without its content (docs/channels.md, "Voice").
    private Task<bool> IgnoreAsync(ChannelInboundReceipt receipt, string disposition, string? error,
        CancellationToken cancellationToken, string? dispositionDetail = null)
    {
        if (receipt.ChannelMode == "voice" && logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(
                "Ignored voice utterance {EventId} from {NativeUserId}: {Disposition} ({Characters} characters)",
                receipt.Id, receipt.NativeUserId, disposition, receipt.Content?.Length ?? 0);
        return store.FinishAsync(receipt, "ignored", disposition, error, cancellationToken, dispositionDetail);
    }

    internal async Task ProcessAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (receipt.AttachmentCleanupPending && await store.HasPendingCurrentAttachmentCleanupAsync(receipt, cancellationToken))
            throw new ChannelInboxAttachmentCleanupException(new IOException(
                "The current source still has a pending managed-copy retirement; only its independent bounded cleanup or explicit reconciliation can settle it."));
        // Delayed input of a closed or replaced route, or of an owner or connection fenced since: it stays what it
        // was, ignored. Nothing downloads, and it can never run under whoever holds the address now. The claim
        // read the lineage; turn creation holds the binding and reads it again before anything runs.
        if (!receipt.LineageCurrent)
        {
            await DiscardAttachmentsAsync(receipt, cancellationToken);
            await IgnoreAsync(receipt, "route_fenced", null, cancellationToken);
            return;
        }
        var prepared = await subconversationRouter.EnsureAsync(receipt, cancellationToken);
        if (prepared.Status == ChannelRoutePreparationStatus.NativeVisibilityPending)
        {
            await store.RequeueAsync(receipt, TimeSpan.FromSeconds(5), "native_visibility_pending", cancellationToken);
            return;
        }
        if (prepared.Status == ChannelRoutePreparationStatus.NativeUnavailable)
        {
            await DiscardAttachmentsAsync(receipt, cancellationToken);
            await IgnoreAsync(receipt, "native_target_unavailable", null, cancellationToken);
            return;
        }
        if (prepared.Status == ChannelRoutePreparationStatus.DeniedOrNotFound)
        {
            await DiscardAttachmentsAsync(receipt, cancellationToken);
            await IgnoreAsync(receipt, "not_authorized",
                null, cancellationToken);
            return;
        }
        if (prepared.Status == ChannelRoutePreparationStatus.ProviderUnavailable)
        {
            await DiscardAttachmentsAsync(receipt, cancellationToken);
            await store.FinishWithResponseAsync(receipt, "failed",
                "provider_unavailable",
                "Harness could not create this sub-conversation because the binding's chat provider is disabled. The binding's owner can choose another provider for the binding under Channels.",
                cancellationToken);
            return;
        }

        if (receipt.Kind == "command")
        {
            await DiscardAttachmentsAsync(receipt, cancellationToken);
            // The adapter refused what this person sent; the route above has authorized them, so they are told why.
            if (receipt.CommandName == ChannelRejections.CommandName)
            {
                var (disposition, reply) = ChannelRejections.Describe(receipt.Content);
                await FailWithResponseAsync(receipt, disposition, reply, cancellationToken);
                return;
            }
            var outcome = await commandService.ExecuteAsync(receipt, cancellationToken);
            if (!outcome.Authorized)
            {
                await IgnoreAsync(receipt, "not_authorized",
                    null, cancellationToken);
                return;
            }
            await store.FinishWithResponseAsync(receipt, outcome.Status,
                outcome.Disposition, outcome.Response!, cancellationToken);
            return;
        }

        // An answer to an MCP server's request for input or to a device confirmation resolves it
        // now, even while the run that asks is active; it is never a turn or steering.
        if (mcpElicitations is not null || deviceConfirmations is not null)
        {
            var answer = await ChannelMcpElicitations.ResolveAsync(store.ConnectionString, mcpElicitations, deviceConfirmations,
                receipt, prepared.ConversationId!.Value, () => DiscardAttachmentsAsync(receipt, cancellationToken), cancellationToken);
            if (await SettledAsync(receipt, answer, cancellationToken)) return;
        }

        // An answer to an ask_user question: recorded while its call has more questions, else the turn that ends the call.
        var question = await ChannelQuestions.ResolveAsync(store.ConnectionString, receipt, prepared.ConversationId!.Value, cancellationToken);
        if (question.Settled is { } settled && await SettledAsync(receipt, settled, cancellationToken))
        {
            broadcaster.NotifyDurableStateChanged(receipt.OwnerUserId, prepared.ConversationId.Value);
            questionCards?.Signal();
            return;
        }
        if (question.Call is { } answeredCall) receipt = receipt with { QuestionId = answeredCall };

        // Model inference runs outside the admission locks. The locked event still owns the final decision.
        var modelVerdict = replyAdmission is null ? null
            : await replyAdmission.ScoreAsync(receipt, prepared.ConversationId!.Value, cancellationToken);
        // A message nobody addressed to the agent is recorded without fetching its files (ChannelAddressedTurns).
        if (receipt.Attachments.Count > 0 && modelVerdict is not { Admits: true }
            && await ChannelAddressedTurns.TryStampUnaddressedAsync(store.ConnectionString, receipt, prepared.ConversationId!.Value, cancellationToken, modelVerdict)
                is { Skip: true } skip)
        {
            await DiscardAttachmentsAsync(receipt, cancellationToken);
            if (await IgnoreAsync(receipt, "agent_name_not_present", null, cancellationToken, skip.Detail))
            {
                if (modelVerdict is not null) await replyAdmission!.RecordAsync(receipt, modelVerdict, false, skip.Detail, cancellationToken);
                if (chatter is not null && receipt.ConversationKind == "group")
                    await chatter.AnnounceAsync(receipt.OwnerUserId, receipt.Id, cancellationToken);
            }
            return;
        }
        if (await StageOrRespondAsync(receipt, () => attachmentIngress.StageAsync(
                receipt, prepared.ConversationId!.Value, prepared.AgentId!.Value, cancellationToken),
                "Harness could not securely download one or more attached files.", cancellationToken) is not { } staged)
            return;
        var attachmentIds = staged.Ids;
        // "/name args" text naming a turn command (a template, /init) is admitted as
        // that command's expanded turn, keeping this message's provenance and order.
        var messageCommand = question.Call is null ? await commandService.ResolveMessageAsync(receipt, cancellationToken) : null;
        if (messageCommand?.Reply is { } commandReply)
        {
            await DiscardAttachmentsAsync(receipt, cancellationToken);
            if (!commandReply.Authorized)
                await IgnoreAsync(receipt, "not_authorized", null, cancellationToken);
            else
                await store.FinishWithResponseAsync(receipt, commandReply.Status, commandReply.Disposition,
                    commandReply.Response!, cancellationToken);
            return;
        }
        // Files the command turn carries (an MCP prompt's images and audio) join the message's own,
        // staged under this event so a retried or failed event retires them with its attachments.
        if (messageCommand?.Turn is { Media.Count: > 0 } mediaTurn)
        {
            if (await StageOrRespondAsync(receipt, () => attachmentIngress.StageCommandMediaAsync(
                    receipt, prepared.ConversationId!.Value, prepared.AgentId!.Value, attachmentIds, mediaTurn.Media!,
                    cancellationToken),
                    "Harness could not stage the files that the command returned.", cancellationToken) is not { } withMedia)
                return;
            attachmentIds = withMedia;
        }
        // A command turn is never delivered as steering: it is its own turn.
        var (admission, steeringTarget) = messageCommand?.Contention is { } contention
            ? (new ConversationTurnAdmissionOutcome(contention), null)
            : await AdmitTurnAsync(receipt, prepared.ConversationId!.Value, attachmentIds, messageCommand?.Turn, question.Content, staged.Note, modelVerdict, cancellationToken);
        // The score row records the addressing decision: answered (admitted, or waiting to be; by the threshold alone when
        // the admission's detail says so) or, once the event is ignored as read (below), left unaddressed.
        if (modelVerdict is not null && admission.Status is ConversationTurnAdmissionStatus.Admitted or ConversationTurnAdmissionStatus.Replayed
                or ConversationTurnAdmissionStatus.Busy or ConversationTurnAdmissionStatus.CompactionPending
                or ConversationTurnAdmissionStatus.WakePending)
            await replyAdmission!.RecordAsync(receipt, modelVerdict, true, admission.DispositionDetail, cancellationToken);
        switch (admission.Status)
        {
            case ConversationTurnAdmissionStatus.Admitted:
            case ConversationTurnAdmissionStatus.Replayed:
                runWakeSignal.Signal();
                typingWakeSignal.Signal();
                activityWakeSignal.Signal();
                if (receipt.ChannelMode == "voice") voiceActivityWakeSignal?.Signal();
                if (question.Call is not null) questionCards?.Signal();
                broadcaster.NotifyDurableStateChanged(
                    receipt.OwnerUserId, admission.ConversationId!.Value);
                if (chatter is not null && receipt.ConversationKind == "group")
                    await chatter.AnnounceAsync(receipt.OwnerUserId, receipt.Id, cancellationToken);
                break;
            case ConversationTurnAdmissionStatus.Busy:
                // A steerable message stays first in its inbox: the active run takes it
                // at its next tool-group boundary, or it becomes the next turn as before.
                await store.RequeueAsync(receipt, TimeSpan.FromSeconds(1),
                    steeringTarget is null ? "waiting_for_active_run" : "waiting_for_steering_boundary",
                    cancellationToken, steeringTarget, admission.DispositionDetail, admission.ConversationId);
                break;
            case ConversationTurnAdmissionStatus.CompactionPending:
                await store.RequeueAsync(receipt, TimeSpan.FromSeconds(5),
                    "waiting_for_conversation_compaction", cancellationToken, dispositionDetail: admission.DispositionDetail,
                    dispositionConversation: admission.ConversationId);
                break;
            case ConversationTurnAdmissionStatus.ScopeSelectionRequired:
                await FailWithResponseAsync(receipt, "scope_selection_required",
                    "Choose the scheduled occurrence to continue in Harness, or reply to its pending question.",
                    cancellationToken);
                break;
            case ConversationTurnAdmissionStatus.StaleQuestion:
                await DiscardAttachmentsAsync(receipt, cancellationToken);
                await store.FinishWithResponseAsync(receipt, "ignored", "stale_question",
                    "That Harness question is no longer pending. Please use the current conversation instead.", cancellationToken);
                break;
            case ConversationTurnAdmissionStatus.WakePending:
                await store.RequeueAsync(receipt, TimeSpan.FromSeconds(1),
                    "waiting_for_conversation_wake", cancellationToken, dispositionDetail: admission.DispositionDetail,
                    dispositionConversation: admission.ConversationId);
                break;
            case ConversationTurnAdmissionStatus.SubagentReadOnly:
                await FailWithResponseAsync(receipt, "subagent_read_only",
                    "Continue this delegated task through its parent conversation.", cancellationToken);
                break;
            case ConversationTurnAdmissionStatus.NotFound:
                await DiscardAttachmentsAsync(receipt, cancellationToken);
                await IgnoreAsync(receipt, "not_authorized", null, cancellationToken);
                break;
            case ConversationTurnAdmissionStatus.AgentNameNotPresent:
                await DiscardAttachmentsAsync(receipt, cancellationToken);
                if (await IgnoreAsync(receipt, "agent_name_not_present", null, cancellationToken, admission.DispositionDetail))
                {
                    if (modelVerdict is not null)
                        await replyAdmission!.RecordAsync(receipt, modelVerdict, false, admission.DispositionDetail, cancellationToken);
                    if (chatter is not null && receipt.ConversationKind == "group")
                        await chatter.AnnounceAsync(receipt.OwnerUserId, receipt.Id, cancellationToken);
                }
                break;
            case ConversationTurnAdmissionStatus.ProviderDisabled:
            case ConversationTurnAdmissionStatus.ProviderUnsupported:
                await FailWithResponseAsync(receipt,
                    "provider_unavailable", admission.RefusedProvider!.ChannelMessage(admission.Status),
                    cancellationToken);
                break;
            case ConversationTurnAdmissionStatus.AttachmentConflict:
                await FailWithResponseAsync(receipt,
                    "attachment_route_changed",
                    "Harness could not attach those files because the bound conversation changed while they were downloading.",
                    cancellationToken);
                break;
            case ConversationTurnAdmissionStatus.SourceRemoved:
                await DiscardAttachmentsAsync(receipt, cancellationToken);
                break;
            case ConversationTurnAdmissionStatus.SourceChanged:
                await DiscardAttachmentsAsync(receipt, cancellationToken);
                wakeSignal.Signal();
                break;
            case ConversationTurnAdmissionStatus.SelectionChanged:
                await FailWithResponseAsync(receipt, "selection_changed",
                    "The conversation's model selection changed while the command was prepared. Send it again.",
                    cancellationToken);
                break;
            default:
                throw new InvalidOperationException(
                    $"Unexpected channel turn admission outcome '{admission.Status}'.");
        }
    }

    // What an answer that another feature's request got settled; false: the message was no answer to it.
    private async Task<bool> SettledAsync(ChannelInboundReceipt receipt, ChannelMcpElicitations.Answer answer, CancellationToken cancellationToken)
    {
        switch (answer.Outcome)
        {
            case ChannelMcpElicitations.AnswerOutcome.Requeue:
                await store.RequeueAsync(receipt, TimeSpan.FromSeconds(2), "waiting_for_earlier_message", cancellationToken);
                return true;
            // Answered: the event was finished (or requeued) in the transaction that settled the request.
            case ChannelMcpElicitations.AnswerOutcome.Finished:
                store.SignalFinished(answer.Finished);
                return true;
            case ChannelMcpElicitations.AnswerOutcome.Reply:
                await DiscardAttachmentsAsync(receipt, cancellationToken);
                await store.FinishWithResponseAsync(receipt, answer.Status!, answer.Disposition!, answer.Content!,
                    cancellationToken, answer.Presentation);
                return true;
            default:
                return false;
        }
    }

    // answerContent: the text of a turn that answers an ask_user call, when it is not the message as sent (ChannelQuestions).
    private async Task<(ConversationTurnAdmissionOutcome Outcome, ChannelSteeringTarget? Steering)> AdmitTurnAsync(
        ChannelInboundReceipt receipt,
        Guid preparedConversationId,
        IReadOnlyList<Guid> attachmentIds,
        CommandTurn? commandTurn,
        string? answerContent,
        string? attachmentNote,
        ChannelReplyAdmission.Verdict? modelVerdict,
        CancellationToken cancellationToken)
    {
        var steering = (ChannelSteeringTarget?)null;
        var outcome = await AdmitTurnAsync(receipt, preparedConversationId, attachmentIds, commandTurn, answerContent, attachmentNote, modelVerdict,
            target => steering = target, cancellationToken);
        return (outcome, steering);
    }

    private async Task<ConversationTurnAdmissionOutcome> AdmitTurnAsync(
        ChannelInboundReceipt receipt,
        Guid preparedConversationId,
        IReadOnlyList<Guid> attachmentIds,
        CommandTurn? commandTurn,
        string? answerContent,
        string? attachmentNote,
        ChannelReplyAdmission.Verdict? modelVerdict,
        Action<ChannelSteeringTarget> steerable,
        CancellationToken cancellationToken)
    {
        const string routeSql = """
            SELECT b.id, COALESCE(sc.conversation_id, b.conversation_id),
                   b.require_agent_name, b.agent_id, b.multi_user, u.display_name, ru.display_name,
                   b.voice_coalescing, rt.bot_id, b.sidechat_enabled
            FROM channel_accounts a
            INNER JOIN channel_bindings b
              ON b.account_id = a.id
            LEFT JOIN channel_account_runtime rt
              ON rt.account_id = a.id
            INNER JOIN channel_allowed_users u
              ON u.binding_id = b.id AND u.owner_user_id = b.owner_user_id
            LEFT JOIN channel_allowed_users ru
              ON ru.binding_id = b.id AND ru.owner_user_id = b.owner_user_id
             AND ru.native_user_id = @reply_user_id
            LEFT JOIN channel_binding_subconversations sc
              ON sc.binding_id=b.id AND sc.owner_user_id=b.owner_user_id
             AND sc.native_subconversation_id=@thread_id
             AND b.routing_mode='subconversation'
            INNER JOIN conversations c
              ON c.id = COALESCE(sc.conversation_id, b.conversation_id)
             AND c.owner_user_id = b.owner_user_id
            WHERE a.id = @account_id AND b.owner_user_id = @owner_user_id
              AND b.id = @binding_id AND b.route_generation = @route_generation
              AND a.connection_generation = @connection_generation
              AND a.enabled AND a.authentication_state IN ('not_required', 'authenticated')
              AND b.enabled AND b.native_available AND b.channel_mode=@channel_mode
              AND b.conversation_kind = @conversation_kind
              AND b.native_scope_id IS NOT DISTINCT FROM @scope_id
              AND b.native_conversation_id = @conversation_id
              AND ((b.routing_mode='single'
                    AND b.native_thread_id IS NOT DISTINCT FROM @thread_id)
                   OR (b.routing_mode='subconversation'
                       AND b.native_thread_id IS NULL AND @thread_id IS NOT NULL
                       AND sc.id IS NOT NULL AND sc.native_available))
              AND u.native_user_id = @user_id AND u.enabled
            FOR UPDATE OF b;
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(store.ConnectionString, receipt.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var ownerLock = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner_user_id FOR NO KEY UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner_user_id", receipt.OwnerUserId);
            await ownerLock.ExecuteScalarAsync(cancellationToken);
        }
        const string sourceSql = """
            SELECT status, content, turn_revision, source_mutation_revision, attempt_count, sender_label,
                   reply_label, created_at, disposition, disposition_detail, voice_others_speaking, voice_speech_milliseconds, conversation_id, voice_unstarted_outbox_id,
                   content_markup
            FROM channel_inbound_events
            WHERE id=@id AND owner_user_id=@owner_user_id
            FOR UPDATE;
            """;
        var turnRevision = 0;
        string? senderLabel;
        string? replyLabel;
        bool recordedModelWake;
        Guid? recordedConversationId;
        DateTime createdAt;
        await using (var source = new NpgsqlCommand(sourceSql, connection, transaction))
        {
            source.Parameters.AddWithValue("id", receipt.Id);
            source.Parameters.AddWithValue("owner_user_id", receipt.OwnerUserId);
            await using var reader = await source.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)
                || reader.GetString(0) != "processing"
                || reader.IsDBNull(1))
                return new(ConversationTurnAdmissionStatus.SourceRemoved);
            turnRevision = reader.GetInt32(2);
            if (reader.GetInt32(4) != receipt.AttemptCount)
                return new(ConversationTurnAdmissionStatus.SourceChanged);
            var overlap = reader.IsDBNull(10) ? (bool?)null : reader.GetBoolean(10);
            var speechMilliseconds = reader.IsDBNull(11) ? (int?)null : reader.GetInt32(11);
            if (turnRevision != receipt.TurnRevision || reader.GetInt64(3) != receipt.SourceMutationRevision
                || overlap != receipt.VoiceOthersSpeaking || speechMilliseconds != receipt.VoiceSpeechMilliseconds
                || (reader.IsDBNull(13) ? (Guid?)null : reader.GetGuid(13)) != receipt.VoiceUnstartedOutboxId)
            {
                await reader.DisposeAsync();
                return await RequeueChangedSourceAsync();
            }
            receipt = receipt with { Content = reader.GetString(1), ContentMarkup = reader.IsDBNull(14) ? null : reader.GetString(14) };
            senderLabel = reader.IsDBNull(5) ? null : reader.GetString(5);
            replyLabel = reader.IsDBNull(6) ? null : reader.GetString(6);
            createdAt = reader.GetDateTime(7);
            recordedModelWake = ChannelReplyAdmission.RecordedModelWake(
                reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9));
            recordedConversationId = reader.IsDBNull(12) ? null : reader.GetGuid(12);
        }
        Guid bindingId;
        Guid conversationId;
        Guid agentId;
        bool requireAgentName;
        bool multiUser;
        bool voiceCoalescing;
        string? botId;
        bool sidechatEnabled;
        await using (var route = new NpgsqlCommand(routeSql, connection, transaction))
        {
            route.Parameters.AddWithValue("account_id", receipt.AccountId);
            route.Parameters.AddWithValue("owner_user_id", receipt.OwnerUserId);
            route.Parameters.Add("binding_id", NpgsqlDbType.Uuid).Value = (object?)receipt.BindingId ?? DBNull.Value;
            route.Parameters.Add("route_generation", NpgsqlDbType.Bigint).Value = (object?)receipt.RouteGeneration ?? DBNull.Value;
            route.Parameters.Add("connection_generation", NpgsqlDbType.Bigint).Value = (object?)receipt.ConnectionGeneration ?? DBNull.Value;
            route.Parameters.AddWithValue("conversation_kind", receipt.ConversationKind);
            ChannelInboxStore.AddNullableText(route, "scope_id", receipt.Address.ScopeId);
            route.Parameters.AddWithValue("conversation_id", receipt.Address.ConversationId);
            ChannelInboxStore.AddNullableText(route, "thread_id", receipt.Address.ThreadId);
            route.Parameters.AddWithValue("user_id", receipt.NativeUserId);
            route.Parameters.AddWithValue("channel_mode", receipt.ChannelMode);
            ChannelInboxStore.AddNullableText(route, "reply_user_id", receipt.RepliedTo?.NativeUserId);
            await using var reader = await route.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new(ConversationTurnAdmissionStatus.NotFound);
            bindingId = reader.GetGuid(0);
            conversationId = reader.GetGuid(1);
            requireAgentName = reader.GetBoolean(2);
            agentId = reader.GetGuid(3);
            multiUser = reader.GetBoolean(4);
            voiceCoalescing = reader.GetBoolean(7);
            botId = reader.IsDBNull(8) ? null : reader.GetString(8);
            sidechatEnabled = reader.GetBoolean(9) && multiUser;
            // Decided on first projection and stored with the admitted turn below, so a
            // replay, a later steering or edit, and a binding toggle all keep these labels.
            senderLabel ??= ChannelSenderLabel.Decide(multiUser, receipt.NativeUserDisplayName, receipt.NativeUserName,
                reader.IsDBNull(5) ? null : reader.GetString(5));
            if (receipt.RepliedTo is { } reply)
                replyLabel ??= ChannelReplyLabel.Decide(reply.NativeUserDisplayName, reply.NativeUserName,
                    reader.IsDBNull(6) ? null : reader.GetString(6));
        }
        if (preparedConversationId != conversationId || modelVerdict is not null && modelVerdict.ConversationId != conversationId)
            return await RequeueChangedSourceAsync();
        recordedModelWake &= recordedConversationId is null || recordedConversationId == conversationId;
        string? agentName = null;
        var admittedDetail = recordedModelWake ? ChannelReplyAdmission.ModelReason : "always";
        // A group text binding with the requirement answers only what addresses the agent (ChannelAddressedTurns).
        var addressedOnly = requireAgentName && receipt.ChannelMode == "text" && receipt.ConversationKind == "group";
        if (requireAgentName && (receipt.ChannelMode == "voice" || addressedOnly))
        {
            // Binding -> agent -> conversation is also the deletion/rotation lock order.
            // A rename does not acquire the owner lock, so retain its row through
            // this admission decision. Match the locked source, never projected reply text.
            await using var agent = new NpgsqlCommand("""
                SELECT name, gender FROM agents
                WHERE id=@agent AND owner_user_id=@owner
                FOR SHARE;
                """, connection, transaction);
            agent.Parameters.AddWithValue("agent", agentId);
            agent.Parameters.AddWithValue("owner", receipt.OwnerUserId);
            string? agentGender;
            await using (var reader = await agent.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                    return new(ConversationTurnAdmissionStatus.NotFound);
                agentName = reader.GetString(0);
                agentGender = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
            if (!recordedModelWake)
            {
                var reason = ChannelAddressedTurns.AddressReason(receipt, agentName, addressedOnly ? botId : null);
                if (reason is null && addressedOnly)
                {
                    if (receipt.QuestionId is not null) reason = "native";
                    else if (commandTurn is not null) reason = "always";
                }
                if (reason is null && ChannelReplyAdmission.CanScore(receipt, sidechatEnabled))
                {
                    if (!receipt.SidechatEnabled || modelVerdict is not null
                        && (modelVerdict.AgentName != agentName || modelVerdict.AgentGender != agentGender))
                        return await RequeueChangedSourceAsync();
                    if (modelVerdict is { Admits: true }) reason = ChannelReplyAdmission.ModelReason;
                }
                if (reason is null)
                {
                    // An unaddressed group receipt still belongs to the resolved conversation.
                    if (addressedOnly || multiUser)
                    {
                        await ChannelAddressedTurns.StampAsync(connection, transaction, receipt.Id, conversationId, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                    }
                    return new(ConversationTurnAdmissionStatus.AgentNameNotPresent,
                        DispositionDetail: ChannelAddressedTurns.UnaddressedDetail(receipt.Content, agentName) ?? "none");
                }
                admittedDetail = reason;
            }
        }
        // Said right after a question that this voice channel heard: its answer. A card's control names its question itself.
        var answeredQuestion = receipt.QuestionId ?? (receipt.ChannelMode == "voice" && commandTurn is null
            ? await ChannelQuestions.SpokenAnswerAsync(connection, transaction, receipt, conversationId, cancellationToken) : null);
        // A plain triggering utterance of a coalescing voice binding (no command, file, control or reply,
        // none of which voice ingress produces) may join or replace other voice turns.
        if (receipt.ChannelMode == "voice" && voiceCoalescing && commandTurn is null && attachmentIds.Count == 0
            && receipt.Attachments.Count == 0 && receipt.QuestionId is null && receipt.RepliedTo is null)
            return Decided(await AdmitVoiceTurnAsync(connection, transaction, receipt, turnRevision, createdAt,
                new(receipt.OwnerUserId, receipt.AccountId, bindingId, conversationId, receipt.Address, multiUser, agentName,
                    ModelScored: agentName is not null && sidechatEnabled),
                senderLabel, admittedDetail, answeredQuestion, cancellationToken));
        var projected = ProjectContent(receipt with
        {
            // Files left out at staging are named after the text, so the model knows they were sent.
            Content = (commandTurn?.Content ?? answerContent ?? receipt.ModelContent!) + (attachmentNote is null ? "" : "\n\n" + attachmentNote),
            // An answer that repeats its question needs no quote of the question's message.
            RepliedTo = answerContent is null ? receipt.RepliedTo : null
        }, senderLabel, replyLabel);
        // The messages nobody addressed to the agent since its last turn come with the one that does, as context.
        var carriesContext = addressedOnly && commandTurn is null && receipt.QuestionId is null;
        if (carriesContext)
            projected = ChannelAddressedTurns.Compose(await ChannelAddressedTurns.ReadAsync(connection, transaction, receipt,
                bindingId, conversationId, createdAt, cancellationToken), projected);
        var outcome = await turnAdmission.AdmitInTransactionAsync(
            connection, transaction, receipt.OwnerUserId, conversationId, projected,
            $"channel:{receipt.Id:N}:{turnRevision}", attachmentIds,
            cancellationToken, answeredQuestion, modelSelection: commandTurn?.Model, channelSourceEventId: receipt.Id,
            goal: commandTurn?.Goal);
        if (outcome.Status == ConversationTurnAdmissionStatus.Busy && commandTurn is null
            && receipt.ChannelMode == "text"
            && attachmentIds.Count == 0 && receipt.Attachments.Count == 0 && receipt.QuestionId is null
            && await SteerableRunAsync(connection, transaction, receipt, bindingId, conversationId,
                cancellationToken) is { } runId)
            steerable(new(runId, bindingId));
        if (outcome.Status is not (
                ConversationTurnAdmissionStatus.Admitted or
                ConversationTurnAdmissionStatus.Replayed))
            return Decided(outcome);
        await AdmitEventAsync(connection, transaction, receipt.Id, bindingId, conversationId, outcome.RunId!.Value,
            senderLabel, replyLabel, admittedDetail, cancellationToken);
        if (carriesContext)
            await ChannelAddressedTurns.MarkCarriedAsync(connection, transaction, receipt, bindingId, conversationId, createdAt,
                cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Decided(outcome);

        // The caller's score row and any requeue retain the locked admission reason.
        ConversationTurnAdmissionOutcome Decided(ConversationTurnAdmissionOutcome decided) =>
            decided with { DispositionDetail = admittedDetail, ConversationId = decided.ConversationId ?? conversationId };

        async Task<ConversationTurnAdmissionOutcome> RequeueChangedSourceAsync()
        {
            await using var requeue = new NpgsqlCommand("""
                UPDATE channel_inbound_events
                SET status='received', available_at=clock_timestamp(), lease_until=NULL, updated_at=clock_timestamp()
                WHERE id=@id AND status='processing';
                """, connection, transaction);
            requeue.Parameters.AddWithValue("id", receipt.Id);
            if (await requeue.ExecuteNonQueryAsync(cancellationToken) != 1)
                return new(ConversationTurnAdmissionStatus.SourceRemoved);
            await transaction.CommitAsync(cancellationToken);
            return new(ConversationTurnAdmissionStatus.SourceChanged);
        }
    }

    // Marks the claimed event admitted to its run and retains the authority that made it eligible to respond.
    private static async Task AdmitEventAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid eventId, Guid bindingId, Guid conversationId, Guid runId, string senderLabel, string? replyLabel,
        string? detail, CancellationToken cancellationToken)
    {
        const string admitSql = """
            WITH admitted AS (
                UPDATE channel_inbound_events
                SET status='admitted', disposition='turn_admitted', disposition_detail=@detail,
                    binding_id=@binding_id, conversation_id=@conversation_id,
                    run_id=@run_id, sender_label=@sender_label, reply_label=@reply_label,
                    lease_until=NULL, error=NULL,
                    updated_at=clock_timestamp()
                WHERE id=@id AND status='processing'
                RETURNING id, owner_user_id
            )
            UPDATE runs r
            SET channel_origin_event_id=admitted.id
            FROM admitted
            WHERE r.id=@run_id
              AND r.owner_user_id=admitted.owner_user_id
              AND r.conversation_id=@conversation_id
              AND (r.channel_origin_event_id IS NULL
                   OR r.channel_origin_event_id=admitted.id);
            """;
        await using var admit = new NpgsqlCommand(admitSql, connection, transaction);
        admit.Parameters.AddWithValue("binding_id", bindingId);
        admit.Parameters.AddWithValue("conversation_id", conversationId);
        admit.Parameters.AddWithValue("run_id", runId);
        admit.Parameters.AddWithValue("id", eventId);
        admit.Parameters.AddWithValue("sender_label", senderLabel);
        ChannelInboxStore.AddNullableText(admit, "reply_label", replyLabel);
        ChannelInboxStore.AddNullableText(admit, "detail", detail);
        if (await admit.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Channel event was no longer leased while admitting it.");
    }

    // Voice turn coalescing (ChannelVoiceCoalescing), in the head event's admission transaction, which
    // holds the owner, event, binding and agent locks. One commit either supersedes the conversation's
    // voice turn that is still being worked on (cancelled first, so admission finds no active run) and
    // admits the combined turn that hides it, or admits the head with every waiting utterance; any
    // refusal rolls all of it back. While an active turn cannot be superseded the head waits (Busy) as
    // before. A finished turn is never superseded: its reply is spoken and this utterance is the next turn.
    private async Task<ConversationTurnAdmissionOutcome> AdmitVoiceTurnAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt,
        int turnRevision,
        DateTime createdAt,
        ChannelVoiceCoalescing.Route route,
        string senderLabel,
        string? admittedDetail,
        Guid? answeredQuestion,
        CancellationToken cancellationToken)
    {
        var head = new ChannelVoiceCoalescing.Utterance(receipt.Id, turnRevision, receipt.NativeUserId, senderLabel,
            receipt.ModelContent!);
        var latest = await ChannelVoiceCoalescing.ReadLatestAsync(connection, transaction, route, providerPlugins,
            cancellationToken);
        var candidate = latest.Candidate;
        if (latest.Contended || latest.Active && candidate is null) return new(ConversationTurnAdmissionStatus.Busy);
        // The superseded turn's utterances are never dropped: they must all fit beside the head.
        if (candidate is not null && (candidate.Utterances.Count + 1 > ChannelVoiceCoalescing.MaximumUtterances
                || candidate.Utterances.Sum(ChannelVoiceCoalescing.ContentBytes) + ChannelVoiceCoalescing.ContentBytes(head)
                    > ChannelVoiceCoalescing.MaximumContentBytes))
            return new(ConversationTurnAdmissionStatus.Busy);
        var carried = candidate is null ? [head] : candidate.Utterances.Append(head).ToList();
        var waiting = await ChannelVoiceCoalescing.ReadWaitingAsync(connection, transaction, route, receipt.Id, createdAt,
            ChannelVoiceCoalescing.MaximumUtterances - carried.Count,
            ChannelVoiceCoalescing.MaximumContentBytes - (long)carried.Sum(ChannelVoiceCoalescing.ContentBytes),
            cancellationToken);
        var utterances = carried.Concat(waiting.Joined).ToList();
        var requestId = ChannelVoiceCoalescing.RequestId(utterances);
        // A turn admitted for exactly these events replays through admission, never superseding again.
        if (candidate is not null)
        {
            await using var existing = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM runs WHERE conversation_id=@conversation AND request_id=@request)",
                connection, transaction);
            existing.Parameters.AddWithValue("conversation", route.ConversationId);
            existing.Parameters.AddWithValue("request", requestId);
            if (await existing.ExecuteScalarAsync(cancellationToken) is true)
                return new(ConversationTurnAdmissionStatus.Busy);
        }
        RunCancellationMutation? cancelled = null;
        if (candidate is not null)
        {
            cancelled = await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction,
                receipt.OwnerUserId, candidate.RunId, cancellationToken)
                ?? throw new InvalidOperationException("A locked active voice turn could not be cancelled.");
        }
        var supersedeId = candidate is null ? (Guid?)null : Guid.NewGuid();
        var outcome = await turnAdmission.AdmitInTransactionAsync(
            connection, transaction, receipt.OwnerUserId, route.ConversationId,
            ChannelVoiceCoalescing.Combine(utterances), requestId, [], cancellationToken,
            // A turn that is superseded answered its question itself, and this one says it again.
            expectedQuestionId: candidate is null ? answeredQuestion : null,
            editRewind: candidate is null ? null
                : new(supersedeId!.Value, candidate.RunId, null, HidesTarget: true, Supersede: true));
        if (outcome.Status is not (ConversationTurnAdmissionStatus.Admitted or ConversationTurnAdmissionStatus.Replayed))
            return outcome;
        if (outcome.Status == ConversationTurnAdmissionStatus.Replayed && candidate is not null)
            throw new InvalidOperationException("A superseding voice turn replayed an earlier admission.");
        await AdmitEventAsync(connection, transaction, receipt.Id, route.BindingId, route.ConversationId,
            outcome.RunId!.Value, senderLabel, null, admittedDetail, cancellationToken);
        await ChannelVoiceCoalescing.RecordAsync(connection, transaction, route, outcome.RunId!.Value, candidate,
            supersedeId, waiting.Joined, waiting.Ignored, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (candidate is not null)
        {
            // Durable first; the worker that still executes the cancelled turn stops at its next check. Before the
            // announcement and the activity record below, which would delay it.
            if (cancelled?.StartedAt is not null) runCancellation?.Cancel(candidate.RunId);
            broadcaster.NotifyDurableStateChanged(receipt.OwnerUserId, route.ConversationId);
            if (cancelled is not null) broadcaster.Complete(receipt.OwnerUserId, route.ConversationId, candidate.RunId);
        }
        if (chatter is not null && receipt.ConversationKind == "group" && (waiting.Joined.Count > 0 || waiting.Ignored.Count > 0))
            await chatter.AnnounceAsync(receipt.OwnerUserId,
                [.. waiting.Joined.Select(item => item.EventId), .. waiting.Ignored.Select(item => item.EventId)], cancellationToken);
        if (candidate is not null && voiceActivity is not null)
            await voiceActivity.RecordAsync(new(receipt.OwnerUserId, receipt.AccountId, "supersede", DateTime.UtcNow,
                receipt.Address.ScopeId, receipt.Address.ConversationId, receipt.NativeUserId,
                NativeMessageId: receipt.NativeMessageId, RunId: outcome.RunId,
                Detail: new
                {
                    supersededRunId = candidate.RunId,
                    generation = candidate.Generation + 1,
                    utterances = utterances.Count,
                    cancelledWhileRunning = cancelled?.StartedAt is not null
                }), CancellationToken.None);
        return outcome;
    }

    // Text input may steer the conversation's active run when that run's tool loop
    // is Harness-owned (deferred tools, no native steering) and it was started from
    // this same channel address, so its reply returns where the message was sent.
    // Voice input, files and question answers stay ordinary queued turns.
    private async Task<Guid?> SteerableRunAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt,
        Guid bindingId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        if (providerPlugins is null) return null;
        await using var command = new NpgsqlCommand("""
            SELECT r.id, COALESCE(r.provider_type, p.type)
            FROM runs r
            INNER JOIN conversations c ON c.id=r.conversation_id AND c.owner_user_id=r.owner_user_id
            INNER JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            INNER JOIN channel_inbound_events origin ON origin.id=r.channel_origin_event_id
                AND origin.owner_user_id=r.owner_user_id
            WHERE r.owner_user_id=@owner AND r.conversation_id=@conversation
              AND r.status IN ('queued','running')
              AND origin.binding_id=@binding AND origin.account_id=@account
              AND origin.native_scope_id IS NOT DISTINCT FROM @scope_id
              AND origin.native_conversation_id=@native_conversation
              AND origin.native_thread_id IS NOT DISTINCT FROM @thread_id
              AND NOT EXISTS (SELECT 1 FROM team_members WHERE conversation_id=r.conversation_id)
              AND NOT EXISTS (SELECT 1 FROM cron_job_runs WHERE run_id=r.id)
              AND EXISTS (SELECT 1 FROM execution_scopes scope
                  WHERE scope.id=r.execution_scope_id AND scope.kind='ordinary');
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        ChannelInboxStore.AddNullableText(command, "scope_id", receipt.Address.ScopeId);
        command.Parameters.AddWithValue("native_conversation", receipt.Address.ConversationId);
        ChannelInboxStore.AddNullableText(command, "thread_id", receipt.Address.ThreadId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var runId = reader.GetGuid(0);
        return providerPlugins.TryGet(reader.GetString(1), out var descriptor)
               && descriptor.Supports(ProviderCapabilities.DeferredToolExecution)
               && !descriptor.Supports(ProviderCapabilities.RunSteering)
            ? runId : null;
    }

    // Stages an event's files; null when a failure was answered (or requeued) instead.
    private async Task<T?> StageOrRespondAsync<T>(
        ChannelInboundReceipt receipt,
        Func<Task<T>> stage,
        string unavailable,
        CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await stage();
        }
        catch (Exception exception) when (exception is AttachmentRetirementCleanupException
            or AttachmentRetirementUnconfirmedException)
        {
            // Initial conflicting-copy retirement is already durable or
            // unconfirmed. An empty later discard is not physical settlement.
            throw new ChannelInboxAttachmentCleanupException(exception);
        }
        catch (ChannelAttachmentUnavailableException exception)
        {
            if (exception.Retryable && receipt.AttemptCount < 5)
            {
                await store.RequeueAsync(receipt,
                    TimeSpan.FromSeconds(1 << receipt.AttemptCount),
                    "attachment_retry", cancellationToken);
                return null;
            }
            await FailWithResponseAsync(receipt, "attachment_unavailable", unavailable, cancellationToken, exception);
            return null;
        }
        catch (ChannelAttachmentLimitException exception)
        {
            await FailWithResponseAsync(receipt,
                "attachment_limit",
                $"Harness accepts at most {AttachmentLimits.TurnLimitDescription}.",
                cancellationToken, exception);
            return null;
        }
        catch (ChannelProtocolException exception)
        {
            await FailWithResponseAsync(receipt, "attachment_unavailable", unavailable, cancellationToken, exception);
            return null;
        }
        catch (Exception exception) when (
            exception is UnsupportedChannelTypeException
                or UnsupportedChannelCapabilityException)
        {
            await FailWithResponseAsync(receipt,
                "provider_unavailable",
                "Harness could not accept the attached files because their channel adapter is unavailable.",
                cancellationToken, exception);
            return null;
        }
    }

    private async Task FailWithResponseAsync(
        ChannelInboundReceipt receipt,
        string disposition,
        string content,
        CancellationToken cancellationToken,
        Exception? primaryFailure = null)
    {
        // Retire under the exact still-processing claim before completing it.
        // Finish then CAS-checks the same identity, so a concurrent native edit
        // retries its own content instead of inheriting this receipt's failure.
        await DiscardAttachmentsAsync(receipt, cancellationToken, primaryFailure);
        await store.FinishWithResponseAsync(receipt, "failed", disposition, content, cancellationToken);
    }

    private async Task DiscardAttachmentsAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken,
        Exception? primaryFailure = null)
    {
        try
        {
            await attachmentIngress.DiscardAsync(receipt, cancellationToken);
        }
        catch (OperationCanceledException) when (primaryFailure is null && cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            throw new ChannelInboxAttachmentCleanupException(primaryFailure is null ? exception
                : new AggregateException("Channel processing and current-claim attachment cleanup failed.", primaryFailure, exception));
        }
    }

    private async Task RecordCleanupFailureAsync(ChannelInboundReceipt receipt,
        ChannelInboxAttachmentCleanupException failure, CancellationToken cancellationToken)
    {
        // The finite existing lease, not a failed/cancelled cleanup task, is the
        // recovery owner. No terminal receipt or public reply is published.
        if (logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning(failure, "Channel inbound event {EventId} retains unconfirmed attachment cleanup", receipt.Id);
        try { await store.RecordAttachmentCleanupFailureAsync(receipt, cancellationToken); }
        catch (Exception persistence) when (persistence is NpgsqlException or TimeoutException)
        {
            // An unavailable DB cannot erase the already durable processing
            // lease. Preserve both faults and let its bounded expiry recover.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(new AggregateException("Channel cleanup and its diagnostic persistence failed.", failure, persistence),
                    "Channel inbound event {EventId} retains its lease while storage is unavailable", receipt.Id);
        }
    }

    private static string ProjectContent(ChannelInboundReceipt receipt, string senderLabel, string? replyLabel) =>
        ChannelInboundContent.Project(receipt.Content!, senderLabel, receipt.RepliedTo?.NativeMessageId,
            receipt.RepliedTo?.NativeUserId, receipt.RepliedTo?.Content, replyLabel);
}

internal sealed record ChannelTypingTarget(
    ChannelAccountContext Account,
    ChannelTypingIndicator Indicator);

internal sealed class ChannelTypingWorker(
    IConfiguration configuration,
    ChannelAdapterCatalog adapters,
    ChannelTypingWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelTypingWorker> logger) : BackgroundService
{
    internal const int MaximumInFlightUpdates = 4;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(4);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly OwnerRotation _rotation = new();
    private Dictionary<Guid, ChannelTypingTarget> _active = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await ReconcileOnceAsync(stoppingToken); }
                catch (Exception exception) when (
                    exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception,
                            "Channel typing reconciliation storage failed; retrying");
                }
                // An indicator that is shown is renewed; with none, there is only a new turn to wait for.
                await wakeSignal.WaitAsync(_active.Count > 0 ? RefreshInterval : wakeSignal.Idle(RefreshInterval), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        var current = await ReadActiveAsync(cancellationToken);

        // Clear completed work first. If one external conversation finished while
        // another began, the final provider-visible state must remain "typing".
        await ApplyTransitionsAsync(_active
            .Where(item => !current.ContainsKey(item.Key))
            .Select(item => item.Value), current.Values, TrySetTypingAsync, cancellationToken);

        _active = current;
    }

    // All durable targets remain eligible. FIFO admission/backpressure bounds
    // native RPCs without truncating the database set; every stop is joined
    // before any start. Cancellation/failure still joins admitted updates.
    internal static async Task ApplyTransitionsAsync(
        IEnumerable<ChannelTypingTarget> stopped, IEnumerable<ChannelTypingTarget> active,
        Func<ChannelTypingTarget, bool, CancellationToken, Task> update,
        CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new List<Task>(MaximumInFlightUpdates);
        Exception? primary = null;
        try
        {
            await ApplyPhaseAsync(stopped, false);
            await ApplyPhaseAsync(active, true);
        }
        catch (Exception failure) { primary = failure; throw; }
        finally { await OwnedTaskSettlement.CancelAndJoinAsync(lifetime, pending, primary); }

        async Task ApplyPhaseAsync(IEnumerable<ChannelTypingTarget> targets, bool isTyping)
        {
            foreach (var target in targets)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (pending.Count == MaximumInFlightUpdates)
                {
                    var completed = await Task.WhenAny(pending);
                    await completed;
                    pending.Remove(completed);
                    lifetime.Token.ThrowIfCancellationRequested();
                }
                pending.Add(update(target, isTyping, lifetime.Token));
            }
            await Task.WhenAll(pending);
            pending.Clear();
        }
    }

    private async Task<Dictionary<Guid, ChannelTypingTarget>> ReadActiveAsync(
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT e.id, a.id, a.state_namespace, a.type, a.configuration::text,
                   e.conversation_kind, e.native_scope_id,
                   e.native_conversation_id, e.native_thread_id, e.native_group_id,
                   e.native_user_id
            FROM channel_inbound_events e
            INNER JOIN runs r
              ON r.channel_origin_event_id=e.id
             AND r.owner_user_id=e.owner_user_id
            INNER JOIN channel_accounts a
              ON a.id=e.account_id
            WHERE e.owner_user_id=@owner
              AND e.status='admitted' AND e.kind='message' AND e.channel_mode='text'
              AND r.status IN ('queued','running')
              AND harness_channel_lineage_current(e.binding_id, e.route_generation, e.connection_generation)
              AND a.enabled
              AND a.authentication_state IN ('not_required','authenticated')
            ORDER BY e.created_at, e.id;
            """;
        var result = new Dictionary<Guid, ChannelTypingTarget>();
        foreach (var owner in await _rotation.ScanAsync(_connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                var account = new ChannelAccountContext(
                    reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
                    ChannelConfiguration.Parse(reader.GetString(4)));
                var indicator = new ChannelTypingIndicator(
                    id, reader.GetString(5),
                    new(reader.IsDBNull(6) ? null : reader.GetString(6),
                        reader.GetString(7),
                        reader.IsDBNull(8) ? null : reader.GetString(8)),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.GetString(5) == "direct" ? reader.GetString(10) : null);
                result.Add(id, new(account, indicator));
            }
        }
        return result;
    }

    private async Task TrySetTypingAsync(
        ChannelTypingTarget target,
        bool isTyping,
        CancellationToken cancellationToken)
    {
        if (!adapters.TryResolveCapability<IChannelOutboundTypingIndicatorsCapability>(
                target.Account.Type, out var capability)
            || capability is null) return;
        try
        {
            await capability.SetTypingAsync(
                target.Account, target.Indicator, isTyping, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Typing is deliberately best-effort and never changes durable turn or
            // delivery outcomes. The next reconciliation retries active indicators.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Channel typing indicator {IndicatorId} could not be updated",
                    target.Indicator.Id);
        }
    }
}

internal sealed record ChannelOutboxItem(
    Guid Id,
    Guid OwnerUserId,
    Guid AccountId,
    string ChannelType,
    int AttemptNumber,
    ChannelDelivery Delivery);

internal sealed class ChannelOutboxStore(
    IConfiguration configuration,
    ChannelTransportWakeSignal wakeSignal,
    ChannelTypingWakeSignal typingWakeSignal,
    ChannelActivityWakeSignal activityWakeSignal,
    ConversationContextService contextService,
    ILogger<ChannelOutboxStore> logger,
    IChannelTurnChangeSource? turnChanges = null)
{
    private static readonly JsonSerializerOptions PresentationJsonOptions = new(
        JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    // The stored form of a validated presentation (channel_outbox.presentation).
    internal static string SerializePresentation(ChannelMessagePresentation presentation) =>
        JsonSerializer.Serialize(ChannelPresentationContract.Validate(presentation), PresentationJsonOptions);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // The idle pass runs this, ProjectResponsesSql and the claim each second for every channel owner, and planning each
    // (1.5-6 ms) costs more than running it (0.1-0.5 ms), so they run prepared: after five executions on a pooled
    // connection PostgreSQL keeps their generic plan.
    private readonly string _presentationSelectSql = BuildPresentationSelectSql(turnChanges);
    private readonly OwnerRotation _rotation = new();

    // Assistant-message rows are inserted atomically by the database trigger.
    // This reconciliation adds the response that has no source message (a
    // terminal failure notice). The claim that follows it prepares and sends both.
    internal async Task ProjectResponsesAsync(CancellationToken cancellationToken, IReadOnlyList<Guid>? owners = null)
    {
        var inserted = 0;
        foreach (var owner in owners ?? await ActiveOwnersAsync(cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(ProjectResponsesSql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await command.PrepareAsync(cancellationToken);
            inserted += await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (inserted > 0)
        {
            typingWakeSignal.Signal();
            activityWakeSignal.Signal();
        }
    }

    // Presentation enrichment is deliberately complete before ClaimAsync changes
    // a row to "sending". Provider metadata lookup can fail or Harness can stop
    // here without creating an indeterminate-delivery record for a frame that was
    // never attempted.
    internal async Task<bool> PrepareNextPresentationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        ChannelPresentationSource? source = null;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(_presentationSelectSql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("maximum_age", MaximumReplyAge);
            await command.PrepareAsync(cancellationToken);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                source = new(
                    reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetGuid(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetInt32(7),
                    reader.GetBoolean(8), reader.GetBoolean(9), reader.GetBoolean(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetBoolean(12), reader.IsDBNull(13) ? null : reader.GetGuid(13));
        }
        if (source is null) return false;

        ChannelPresentationProjection projection;
        ChannelTurnChanges? changes;
        string? presentation;
        try
        {
            projection = await BuildPresentationAsync(source, cancellationToken);
            changes = IsFinalReply(source) && turnChanges is not null
                ? await ReadTurnChangesAsync(turnChanges, source, cancellationToken)
                : null;
            // A summary that does not fit the reply is left out, and so is its diff: the diff is never
            // sent without the summary that introduces it.
            if (changes is not null && WithChanges(projection, changes.Summary) is { } withChanges) projection = withChanges;
            else changes = null;
            presentation = projection.Presentation is null ? null : SerializePresentation(projection.Presentation);
        }
        catch (Exception exception) when (exception is not (NpgsqlException or TimeoutException)
            && !cancellationToken.IsCancellationRequested)
        {
            // One reply that cannot be presented is sent as its plain text. Escaping here, it would end the worker, and with
            // it the server, again on every start until the reply is too old to send.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Channel delivery {DeliveryId} could not be presented; it is sent as plain text", source.Id);
            (projection, changes, presentation) = (new(source.Content, null), null, null);
        }
        const string updateSql = """
            UPDATE channel_outbox
            SET content=@content, presentation=@presentation,
                generated_file_name=@file_name, generated_file_media_type=@file_media_type,
                generated_file=@file,
                presentation_pending=false, updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='queued' AND presentation_pending;
            """;
        await using var updateOwnerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var update = new NpgsqlCommand(updateSql, updateOwnerDb.Connection);
        update.Parameters.AddWithValue("id", source.Id);
        update.Parameters.AddWithValue("owner", ownerUserId);
        update.Parameters.AddWithValue("content", projection.Content);
        update.Parameters.Add("presentation", NpgsqlDbType.Jsonb).Value = (object?)presentation ?? DBNull.Value;
        update.Parameters.Add("file_name", NpgsqlDbType.Text).Value =
            (object?)changes?.File?.FileName ?? DBNull.Value;
        update.Parameters.Add("file_media_type", NpgsqlDbType.Text).Value =
            (object?)changes?.File?.MediaType ?? DBNull.Value;
        update.Parameters.Add("file", NpgsqlDbType.Bytea).Value =
            (object?)changes?.File?.Content ?? DBNull.Value;
        return await update.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // The final reply of a run: its last assistant message after success, or the failure notice.
    private static bool IsFinalReply(ChannelPresentationSource source) =>
        source.EventKind == "message" && source.RunId is not null
        && (source.SourceRunSequence is null || source.IsTerminalAssistant);

    // The diff rides with the reply's own files; it is left out (and the summary says so) when it
    // would exceed the per-delivery file count or the channel's per-message upload total.
    private async Task<ChannelTurnChanges?> ReadTurnChangesAsync(
        IChannelTurnChangeSource source,
        ChannelPresentationSource reply,
        CancellationToken cancellationToken)
    {
        var changes = await source.ReadAsync(
            reply.OwnerUserId, reply.RunId!.Value, reply.AttachDiff, cancellationToken);
        if (changes?.File is not { } file) return changes;
        long count = 0, bytes = 0;
        if (reply.SourceMessageId is { } messageId)
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, reply.OwnerUserId, cancellationToken);
            var connection = ownerDb.Connection;
            await using var command = new NpgsqlCommand("""
                SELECT count(*), COALESCE(sum(byte_length), 0)::bigint
                FROM message_attachments
                WHERE owner_user_id=@owner AND message_id=@message;
                """, connection);
            command.Parameters.AddWithValue("owner", reply.OwnerUserId);
            command.Parameters.AddWithValue("message", messageId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            count = reader.GetInt64(0);
            bytes = reader.GetInt64(1);
        }
        // Core's turn contract only: a transport's narrower limits (CloakOutboundAttachmentLimits)
        // are applied at delivery, which names every file it leaves out.
        return count < AttachmentLimits.MaxFilesPerTurn
               && bytes + file.Content.Length <= AttachmentLimits.MaxTurnBytes
            ? changes
            : changes with
            {
                Summary = changes.Summary + "\n(The diff was not attached: this reply already carries the most files a message can hold.)",
                File = null
            };
    }

    // The outbox content bound (channel_outbox.content); a reply already at it keeps its text
    // unchanged rather than failing every presentation attempt.
    internal const int MaxOutboxContentCharacters = 1_048_576;

    /// <summary>The reply with the change summary appended, or null when it would exceed the outbox content bound.</summary>
    internal static ChannelPresentationProjection? WithChanges(
        ChannelPresentationProjection projection,
        string summary)
    {
        // Its last line can be a file name that ends in a space, which a presentation section must not.
        summary = summary.TrimEnd();
        var content = projection.Content.TrimEnd() + "\n\n" + summary;
        if (content.Length > MaxOutboxContentCharacters) return null;
        if (projection.Presentation is not { } presentation
            || presentation.Sections.Count >= ChannelPresentationContract.MaxSections
            || summary.Length > ChannelPresentationContract.MaxSectionContentCharacters)
            return new(content, null);
        return new(content, presentation with
        {
            Sections = [.. presentation.Sections,
                new(ChannelPresentationSectionKind.Detail, "Changes", summary)]
        });
    }

    private const string ProjectResponsesSql = """
        WITH checkpoint AS (
            SELECT started_at
            FROM channel_projection_checkpoints
            WHERE projection='assistant_messages_v1'
        )
        INSERT INTO channel_outbox (
            id, owner_user_id, account_id, source_event_id, source_run_id,
            source_message_id, source_run_sequence,
            conversation_kind,
            native_scope_id, native_conversation_id, native_thread_id,
            native_target_user_id, native_group_id, content,
            presentation_pending, available_at, created_at)
        SELECT gen_random_uuid(), e.owner_user_id, e.account_id, e.id, r.id,
               NULL, NULL,
               e.conversation_kind, e.native_scope_id, e.native_conversation_id,
               e.native_thread_id,
               CASE WHEN e.conversation_kind='direct'
                    THEN e.native_user_id ELSE NULL END,
               e.native_group_id, 'Harness could not complete that request. You can send it again; the error is shown in the Harness web app.',
               true, COALESCE(r.completed_at, r.created_at),
               COALESCE(r.completed_at, r.created_at)
        FROM runs r
        INNER JOIN channel_inbound_events e
          ON e.id=r.channel_origin_event_id
         AND e.owner_user_id=r.owner_user_id
        CROSS JOIN checkpoint c
        WHERE r.owner_user_id=@owner
          AND e.status='admitted' AND e.kind='message'
          AND e.channel_mode='text' AND r.status='failed'
          AND COALESCE(r.completed_at, r.created_at) >= c.started_at
          AND NOT EXISTS (
              SELECT 1
              FROM channel_outbox existing
              WHERE existing.source_run_id=r.id
                AND existing.source_run_sequence IS NULL
          )
        ON CONFLICT DO NOTHING;
        """;

    // A queued reply (o, its event e, its run r) that is its run's final reply while the turn-change
    // source still awaits the run's settlement (bounded by that source).
    private static string HeldFinalReplySql(IChannelTurnChangeSource? turnChanges) => $$"""
        (o.source_run_id IS NOT NULL AND e.kind='message'
            AND (o.source_run_sequence IS NULL
                 OR r.status='succeeded' AND NOT EXISTS (
                     SELECT 1 FROM messages later
                     WHERE later.run_id=o.source_run_id
                       AND later.owner_user_id=o.owner_user_id
                       AND later.role='assistant'
                       AND later.run_sequence > o.source_run_sequence))
            AND {{turnChanges?.AwaitingSql("r") ?? "FALSE"}})
        """;

    // The turn-change source contributes its bounded wait predicate.
    private static string BuildPresentationSelectSql(IChannelTurnChangeSource? turnChanges) => $$"""
            SELECT o.id, o.content, e.kind, e.disposition, o.source_run_id,
                   e.owner_user_id, r.status, o.source_run_sequence,
                   o.source_run_sequence IS NOT NULL
                   AND r.status='succeeded'
                   AND NOT EXISTS (
                       SELECT 1
                       FROM messages later
                       WHERE later.run_id=o.source_run_id
                         AND later.owner_user_id=o.owner_user_id
                         AND later.role='assistant'
                         AND later.run_sequence > o.source_run_sequence
                   ),
                   COALESCE(b.show_thinking, TRUE),
                   COALESCE(b.show_token_usage, TRUE), e.command_name,
                   COALESCE(b.attach_diff, FALSE), o.source_message_id
            FROM channel_outbox o
            INNER JOIN channel_inbound_events e ON e.id=o.source_event_id
            LEFT JOIN channel_bindings b
              ON b.id=e.binding_id AND b.owner_user_id=e.owner_user_id
            LEFT JOIN runs r
              ON r.id=o.source_run_id AND r.owner_user_id=e.owner_user_id
            WHERE o.owner_user_id=@owner
              AND o.status='queued' AND o.presentation_pending
              AND o.available_at <= clock_timestamp()
              AND harness_channel_lineage_current(o.binding_id, o.route_generation, o.connection_generation)
              -- A run's final reply waits (bounded) until the run's changes are recorded,
              -- holding later replies of its route behind it.
              AND NOT {{HeldFinalReplySql(turnChanges)}}
              -- A stale reply (MaximumReplyAge) is not projected, and does not hold the replies behind it: the claim
              -- that follows fails it.
              AND o.created_at >= statement_timestamp() - @maximum_age
              AND NOT EXISTS (
                  SELECT 1
                  FROM channel_outbox earlier
                  WHERE earlier.owner_user_id=o.owner_user_id
                    AND earlier.account_id=o.account_id
                    AND earlier.conversation_kind=o.conversation_kind
                    AND earlier.native_scope_id IS NOT DISTINCT FROM o.native_scope_id
                    AND earlier.native_conversation_id=o.native_conversation_id
                    AND earlier.native_thread_id IS NOT DISTINCT FROM o.native_thread_id
                    AND earlier.native_target_user_id IS NOT DISTINCT FROM o.native_target_user_id
                    AND earlier.native_group_id IS NOT DISTINCT FROM o.native_group_id
                    AND (earlier.status='sending'
                         OR earlier.status='queued' AND earlier.created_at >= statement_timestamp() - @maximum_age)
                    AND CASE
                        WHEN earlier.source_run_id IS NOT NULL
                         AND earlier.source_run_id=o.source_run_id
                         AND (earlier.source_run_sequence IS NOT NULL
                              OR o.source_run_sequence IS NOT NULL)
                        THEN earlier.source_run_sequence IS NOT NULL
                         AND (o.source_run_sequence IS NULL
                              OR earlier.source_run_sequence < o.source_run_sequence)
                        ELSE (earlier.created_at, earlier.id)
                           < (o.created_at, o.id)
                        END
              )
            ORDER BY o.available_at, o.created_at,
                     o.source_run_sequence NULLS LAST, o.id
            LIMIT 1;
            """;

    private async Task<ChannelPresentationProjection> BuildPresentationAsync(
        ChannelPresentationSource source,
        CancellationToken cancellationToken)
    {
        if (source.EventKind != "message")
            return ProjectCommand(source);
        if (source.SourceRunSequence is not null && !source.IsTerminalAssistant)
            return ProjectAssistantUpdate(source.Content);
        if (source.RunStatus != "succeeded" || source.RunId is not Guid runId)
            return ProjectNotice(source.Content, "Harness request failed",
                ChannelPresentationTone.Error);
        var displayContent = source.Content.Trim();
        if (displayContent.Length > ChannelPresentationContract.MaxSectionContentCharacters)
            return new(source.Content, null);

        var question = await ReadQuestionAsync(
            source.OwnerUserId, runId, cancellationToken);
        var metric = source.ShowTokenUsage
            ? await TryReadContextMetricAsync(
                source.OwnerUserId, runId, cancellationToken)
            : new ContextMetricProjection([], null);
        if (question is not null)
        {
            return ChannelQuestions.Present(question.Value.Call, question.Value.Arguments, 0, metric.Metrics, metric.Footer);
        }

        var reasoning = source.ShowThinking
            ? await ReadReasoningExcerptAsync(
                source.OwnerUserId, runId, cancellationToken)
            : null;
        var sections = new List<ChannelPresentationSection>();
        if (reasoning is not null)
            sections.Add(new(
                ChannelPresentationSectionKind.Reasoning,
                reasoning.Value.Truncated ? "Thinking (excerpt)" : "Thinking",
                reasoning.Value.Content,
                Collapsible: true,
                InitiallyExpanded: false,
                reasoning.Value.Truncated));
        sections.Add(new(
            ChannelPresentationSectionKind.Answer,
            "Response",
            displayContent));
        return new(source.Content, new(
            ChannelPresentationKind.TurnResult,
            "Harness response",
            Summary(displayContent),
            sections.AsReadOnly(),
            metric.Metrics,
            ChannelPresentationTone.Success,
            Footer: metric.Footer));
    }

    private static ChannelPresentationProjection ProjectAssistantUpdate(string content)
    {
        var displayContent = content.Trim();
        return displayContent.Length > ChannelPresentationContract.MaxSectionContentCharacters
            ? new(content, null)
            : new(content, new(
                ChannelPresentationKind.TurnUpdate,
                "Harness update",
                Summary(displayContent),
                [new(ChannelPresentationSectionKind.Answer, "Update", displayContent)],
                Tone: ChannelPresentationTone.Informational));
    }

    private static ChannelPresentationProjection ProjectCommand(
        ChannelPresentationSource source)
    {
        var displayContent = source.Content.Trim();
        if (displayContent.Length > ChannelPresentationContract.MaxSectionContentCharacters)
            return new(source.Content, null);
        var title = source.CommandName switch
        {
            "status" => "Harness status",
            "model" => "Harness model",
            "think" => "Harness thinking",
            "help" => "Harness commands",
            "stop" or "cancel" => "Harness cancellation",
            "new" => "Harness conversation",
            ChannelRejections.CommandName => "Harness",
            { } name => "Harness /" + name,
            null => "Harness"
        };
        var tone = CommandTones.For(source.Disposition ?? string.Empty) switch
        {
            CommandTone.Success => ChannelPresentationTone.Success,
            CommandTone.Error => ChannelPresentationTone.Error,
            CommandTone.Warning => ChannelPresentationTone.Warning,
            _ => ChannelPresentationTone.Informational
        };
        var detail = displayContent.StartsWith(title, StringComparison.Ordinal)
            && displayContent.Length > title.Length
            && displayContent[title.Length] is '\r' or '\n'
                ? displayContent[title.Length..].TrimStart()
                : displayContent;
        return new(source.Content, new(
            ChannelPresentationKind.CommandResult,
            title,
            Summary(displayContent),
            [new(ChannelPresentationSectionKind.Detail, "Details", detail)],
            Tone: tone));
    }

    private static ChannelPresentationProjection ProjectNotice(
        string content,
        string title,
        ChannelPresentationTone tone) =>
        content.Trim().Length > ChannelPresentationContract.MaxSectionContentCharacters
            ? new(content, null)
            : new(content, new(
                ChannelPresentationKind.Notice,
                title,
                Summary(content),
                [new(ChannelPresentationSectionKind.Detail, "Details", content.Trim())],
                Tone: tone));

    private async Task<(Guid Call, AskUserTool.Arguments Arguments)?> ReadQuestionAsync(
        Guid ownerUserId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, provider_tool_name, provider_arguments_json, status
            FROM tool_executions
            WHERE run_id=@run_id AND owner_user_id=@owner_user_id
              AND status='succeeded'
            ORDER BY run_sequence DESC, id DESC LIMIT 1;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        if (reader.IsDBNull(1)
            || !string.Equals(reader.GetString(1), AskUserTool.Name,
                StringComparison.Ordinal)
            || reader.IsDBNull(2)
            || !string.Equals(reader.GetString(3), "succeeded",
                StringComparison.Ordinal))
            return null;
        var executionId = reader.GetGuid(0);
        var argumentsJson = reader.GetString(2);
        if (AskUserTool.TryParseArguments(argumentsJson, out var arguments, out _))
            return (executionId, arguments!);
        if (logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning(
                "Run {RunId} contained invalid durable ask_user arguments; using its plain response",
                runId);
        return null;
    }

    private async Task<ContextMetricProjection> TryReadContextMetricAsync(
        Guid ownerUserId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        Guid? conversationId = null;
        long? providerContextTokens = null;
        long? providerContextMaximum = null;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand("""
                SELECT conversation_id, provider_context_tokens,
                       provider_context_maximum_tokens
                FROM runs
                WHERE id=@run_id AND owner_user_id=@owner_user_id;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("run_id", runId);
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                conversationId = reader.GetGuid(0);
                providerContextTokens = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                providerContextMaximum = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            }
        }
        if (conversationId is null)
            return new([], "Context utilization unavailable");
        if (providerContextTokens is long current
            && providerContextMaximum is long maximum)
            return new([new("Provider context (last report)", current, maximum, "tokens")], null);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var estimate = await contextService.EstimateAsync(
                conversationId.Value, ownerUserId, null, timeout.Token);
            return estimate is null
                ? new([], "Context utilization unavailable")
                : new([new("Stored context estimate", estimate.CurrentPromptTokens,
                    estimate.ContextMaximum, "tokens")],
                    "Excludes transient runtime metadata; output space is not reserved. Not live usage or a compaction countdown.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Context utilization timed out for channel run {RunId}", runId);
            return new([], "Context utilization unavailable");
        }
        catch (Exception exception) when (exception is not NpgsqlException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug(exception,
                    "Context utilization was unavailable for channel run {RunId}", runId);
            return new([], "Context utilization unavailable");
        }
    }

    private async Task<ReasoningExcerpt?> ReadReasoningExcerptAsync(
        Guid ownerUserId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT right(content, 4000), char_length(content) > 4000, total_count
            FROM (
                SELECT content, run_sequence, id, count(*) OVER () AS total_count
                FROM reasoning_messages
                WHERE run_id=@run_id AND owner_user_id=@owner_user_id
            ) reasoning
            ORDER BY run_sequence DESC, id DESC LIMIT 4;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var newestFirst = new List<string>();
        var truncated = false;
        long total = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            newestFirst.Add(reader.GetString(0));
            truncated |= reader.GetBoolean(1);
            total = reader.GetInt64(2);
        }
        if (newestFirst.Count == 0) return null;
        truncated |= total > newestFirst.Count;
        newestFirst.Reverse();
        var content = string.Join("\n\n", newestFirst);
        if (content.Length > 8_000)
        {
            var start = content.Length - 7_999;
            if (char.IsLowSurrogate(content[start])
                && char.IsHighSurrogate(content[start - 1]))
                start++;
            content = "…" + content[start..];
            truncated = true;
        }
        // The excerpt can be blank although the reasoning is not: some models end theirs in thousands of line breaks.
        content = content.Trim();
        return content.Length == 0 ? null : new(content, truncated);
    }

    private static string Summary(string content)
    {
        var firstLine = content.Split(['\r', '\n'], 2)[0].Trim();
        return TextBounds.Ellipsize(firstLine.Length == 0 ? content.Trim() : firstLine,
            ChannelPresentationContract.MaxSummaryCharacters);
    }

    /// <summary>The owners one idle pass visits: its projection and its claim share this read.</summary>
    internal Task<IReadOnlyList<Guid>> ActiveOwnersAsync(CancellationToken cancellationToken) =>
        ChannelOwners.ActiveAsync(_connectionString, cancellationToken);

    internal async Task<ChannelOutboxItem?> ClaimAsync(CancellationToken cancellationToken, IReadOnlyList<Guid>? owners = null)
    {
        var prepared = false;
        var item = await _rotation.ClaimAsync(owners ?? await ActiveOwnersAsync(cancellationToken), async owner =>
        {
            prepared |= await PrepareNextPresentationAsync(owner, cancellationToken);
            return await ClaimAsync(owner, cancellationToken);
        });
        if (prepared)
        {
            typingWakeSignal.Signal();
            activityWakeSignal.Signal();
            // Only a pass that prepared a reply asks for the next one at once: each takes a reply out of the pending
            // ones, so this ends. A reply waiting behind an earlier one of its address, however long that takes to be
            // sent, asks for nothing (no busy loop).
            if (item is null) wakeSignal.Signal();
        }
        return item;
    }

    // A send still "sending" after its lease: nothing but a stopped process or lost storage leaves one, whether or not its
    // route has closed since (ChannelRouteLifecycle.SettleDeliverySql records the same).
    internal const string LostSendError =
        "Harness restarted or lost storage while a channel send was in progress; delivery is unknown.";

    // Before each claim, in its transaction: a reply still queued an hour after it was written fails unsent
    // (MaximumReplyAge) and stops holding later replies of its address, and a send whose lease ran out becomes
    // uncertain. Outbox lock order: a statement that may wait on several channel_outbox rows first locks every row it
    // changes in id order (locked), as route settlement (ChannelRouteLifecycle.SettleDeliverySql) and an account's
    // release do; a statement that locks one row, or skips locked rows (the claim's candidate), waits on no second
    // row. So two of them cannot each hold a row the other waits for. The voice
    // outbox follows the same order (ChannelVoiceOutboxStore.RecoverSql).
    internal const string ExpireSql = $"""
        WITH locked AS MATERIALIZED (
            SELECT id FROM channel_outbox
            WHERE owner_user_id=@owner
              AND (status='queued' AND created_at < statement_timestamp() - @maximum_age
                   OR status='sending' AND lease_until < clock_timestamp())
            ORDER BY id
            FOR UPDATE
        ), stale AS (
            UPDATE channel_outbox
            SET status='failed', presentation_pending=FALSE, lease_until=NULL,
                last_error=@stale_error, updated_at=clock_timestamp()
            WHERE id=ANY(ARRAY(SELECT id FROM locked)) AND status='queued'
              AND created_at < statement_timestamp() - @maximum_age
        ), recovered AS (
            UPDATE channel_outbox
            SET status='indeterminate', lease_until=NULL,
                dispatched_at=COALESCE(dispatched_at, clock_timestamp()),
                last_error='{LostSendError}',
                updated_at=clock_timestamp()
            WHERE id=ANY(ARRAY(SELECT id FROM locked)) AND status='sending' AND lease_until < clock_timestamp()
            RETURNING id, attempt_count
        )
        UPDATE channel_delivery_attempts d
        SET outcome='indeterminate',
            error='{LostSendError}',
            completed_at=clock_timestamp()
        FROM recovered r
        WHERE d.outbox_id=r.id AND d.attempt_number=r.attempt_count
          AND d.outcome='sending';
        """;

    // Deleting conversations deletes their runs' text and voice outbox rows (source_run_id ON DELETE CASCADE; a row's
    // source message is one of its run's) in the cascade's own order, run by run. A deletion locks those rows first, in id
    // order and text before voice as route settlement does, so it keeps the outbox lock order (ExpireSql) and cannot hold
    // one row while it waits for another that the expiry or settlement holds.
    // The cascade then deletes rows it already holds. Account purge needs none of this: no claim runs for an account that
    // is not active, and settlement serializes with it on the account row.
    private const string LockConversationDeliverySql = """
        SELECT 1 FROM channel_outbox
        WHERE owner_user_id=@owner AND id IN (
            SELECT reply.id FROM runs r JOIN channel_outbox reply ON reply.source_run_id=r.id
            WHERE r.owner_user_id=@owner AND r.conversation_id=ANY(@conversations)
            UNION ALL
            SELECT scheduled.id FROM runs r JOIN channel_outbox scheduled ON scheduled.source_cron_run_id=r.id
            WHERE r.owner_user_id=@owner AND r.conversation_id=ANY(@conversations))
        ORDER BY id FOR UPDATE;
        SELECT 1 FROM channel_voice_outbox
        WHERE owner_user_id=@owner AND source_run_id IN (
            SELECT id FROM runs WHERE owner_user_id=@owner AND conversation_id=ANY(@conversations))
        ORDER BY id FOR UPDATE;
        """;

    /// <summary>Before deleting <paramref name="conversations"/> in this transaction: locks the outbox rows the deletion
    /// cascades to, in the outbox lock order.</summary>
    internal static async Task LockConversationDeliveryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        Guid[] conversations, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockConversationDeliverySql, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversations", conversations);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<ChannelOutboxItem?> ClaimAsync(Guid owner, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH candidate AS (
                SELECT o.id FROM channel_outbox o
                WHERE o.owner_user_id=@owner
                  -- The admitting route generation, never whoever holds this address now.
                  AND harness_channel_lineage_current(o.binding_id, o.route_generation, o.connection_generation)
                  AND o.available_at <= clock_timestamp()
                  AND o.status='queued' AND NOT o.presentation_pending
                  AND o.created_at >= statement_timestamp() - @maximum_age
                  AND NOT EXISTS (
                      SELECT 1
                      FROM channel_outbox earlier
                      WHERE earlier.owner_user_id=o.owner_user_id
                        AND earlier.account_id=o.account_id
                        AND earlier.conversation_kind=o.conversation_kind
                        AND earlier.native_scope_id IS NOT DISTINCT FROM o.native_scope_id
                        AND earlier.native_conversation_id=o.native_conversation_id
                        AND earlier.native_thread_id IS NOT DISTINCT FROM o.native_thread_id
                        AND earlier.native_target_user_id IS NOT DISTINCT FROM o.native_target_user_id
                        AND earlier.native_group_id IS NOT DISTINCT FROM o.native_group_id
                        AND (earlier.status='sending'
                             OR earlier.status='queued' AND earlier.created_at >= statement_timestamp() - @maximum_age)
                        AND CASE
                            WHEN earlier.source_run_id IS NOT NULL
                             AND earlier.source_run_id=o.source_run_id
                             AND (earlier.source_run_sequence IS NOT NULL
                                  OR o.source_run_sequence IS NOT NULL)
                            THEN earlier.source_run_sequence IS NOT NULL
                             AND (o.source_run_sequence IS NULL
                                  OR earlier.source_run_sequence < o.source_run_sequence)
                            ELSE (earlier.created_at, earlier.id)
                               < (o.created_at, o.id)
                            END
                  )
                ORDER BY o.available_at, o.created_at,
                         o.source_run_sequence NULLS LAST, o.id
                FOR UPDATE OF o SKIP LOCKED LIMIT 1
            ), claimed AS (
                UPDATE channel_outbox o
                SET status='sending', attempt_count=attempt_count+1,
                    lease_until=clock_timestamp()+interval '3 minutes',
                    updated_at=clock_timestamp()
                FROM candidate WHERE o.id=candidate.id
                -- Every column but the generated file's bytes, which are read when the transport sends them.
                RETURNING o.id, o.account_id, o.attempt_count, o.conversation_kind, o.native_scope_id,
                    o.native_conversation_id, o.native_thread_id, o.native_target_user_id, o.native_group_id,
                    o.content, o.presentation, o.source_event_id, o.source_message_id, o.owner_user_id,
                    o.generated_file_name, o.generated_file_media_type,
                    octet_length(o.generated_file)::bigint AS generated_file_length
            ), attempt AS (
                INSERT INTO channel_delivery_attempts (
                    id, outbox_id, attempt_number, outcome)
                SELECT gen_random_uuid(), id, attempt_count, 'sending' FROM claimed
            )
            SELECT claimed.id, claimed.account_id, a.type, claimed.attempt_count,
                   claimed.conversation_kind,
                   claimed.native_scope_id, claimed.native_conversation_id,
                   claimed.native_thread_id, claimed.native_target_user_id,
                   claimed.native_group_id, claimed.content,
                   claimed.presentation::text,
                   e.native_message_id, e.native_user_id, e.occurred_at,
                   claimed.source_message_id, claimed.owner_user_id,
                   claimed.generated_file_name, claimed.generated_file_media_type,
                   claimed.generated_file_length
            FROM claimed
            INNER JOIN channel_accounts a ON a.id=claimed.account_id
            -- A scheduled job's result (source_cron_run_id) has no source event: it is a message, not a reply to one.
            LEFT JOIN channel_inbound_events e ON e.id=claimed.source_event_id;
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // One round trip: the expiry, then the claim.
        await using var batch = new NpgsqlBatch(connection, transaction);
        var expire = new NpgsqlBatchCommand(ExpireSql);
        expire.Parameters.AddWithValue("owner", owner);
        expire.Parameters.AddWithValue("maximum_age", MaximumReplyAge);
        expire.Parameters.AddWithValue("stale_error", StaleReplyError);
        var claim = new NpgsqlBatchCommand(sql);
        claim.Parameters.AddWithValue("owner", owner);
        claim.Parameters.AddWithValue("maximum_age", MaximumReplyAge);
        batch.BatchCommands.Add(expire);
        batch.BatchCommands.Add(claim);
        await batch.PrepareAsync(cancellationToken);
        Guid id;
        Guid accountId;
        string channelType;
        int attempt;
        string conversationKind;
        ChannelNativeAddress address;
        string? targetUserId;
        string? groupId;
        string content;
        ChannelMessagePresentation? presentation;
        ChannelNativeReply? replyTo;
        string sourceNativeUserId;
        Guid? sourceMessageId;
        ChannelAttachmentUpload? generated = null;
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
        {
            while (reader.FieldCount == 0 && await reader.NextResultAsync(cancellationToken))
            {
            }
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            id = reader.GetGuid(0);
            accountId = reader.GetGuid(1);
            channelType = reader.GetString(2);
            attempt = reader.GetInt32(3);
            conversationKind = reader.GetString(4);
            address = new(reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7));
            targetUserId = reader.IsDBNull(8) ? null : reader.GetString(8);
            groupId = reader.IsDBNull(9) ? null : reader.GetString(9);
            content = reader.GetString(10);
            presentation = reader.IsDBNull(11)
                ? null
                : ChannelPresentationContract.Validate(
                    JsonSerializer.Deserialize<ChannelMessagePresentation>(
                        reader.GetString(11), PresentationJsonOptions)
                    ?? throw new ChannelProtocolException(
                        "Stored channel presentation could not be decoded."));
            sourceNativeUserId = reader.IsDBNull(13) ? "" : reader.GetString(13);
            replyTo = reader.IsDBNull(14)
                ? null
                : new(reader.GetString(12), sourceNativeUserId,
                    reader.GetDateTime(14));
            sourceMessageId = reader.IsDBNull(15) ? null : reader.GetGuid(15);
            if (!reader.IsDBNull(17))
            {
                var fileName = reader.GetString(17);
                generated = new(fileName, "file", reader.GetString(18), reader.GetInt64(19),
                    token => OpenStoredFileAsync(GeneratedFileSql, owner, id, null, fileName, token));
            }
        }
        IReadOnlyList<ChannelAttachmentUpload> attachments = sourceMessageId is { } messageId
            ? await ReadAttachmentsAsync(
                connection, transaction, owner, messageId, cancellationToken)
            : Array.Empty<ChannelAttachmentUpload>();
        if (generated is not null) attachments = [.. attachments, generated];
        await transaction.CommitAsync(cancellationToken);
        var delivery = new ChannelDelivery(id, conversationKind, address,
            targetUserId, groupId, content, replyTo,
            // A reply in a group mentions the person it answers; a scheduled job's result answers nobody in particular.
            conversationKind == "group" && sourceNativeUserId.Length > 0
                ? [new ChannelMentionTarget("user", sourceNativeUserId)]
                : Array.Empty<ChannelMentionTarget>(),
            attachments,
            presentation);
        return new(id, owner, accountId, channelType, attempt, delivery);
    }

    // The claim reads each file's description; its bytes are read only when the transport opens it (ChannelAttachmentUpload).
    // An assistant message's files are never rewritten (content = byte_length by constraint), so a later read returns the
    // claim's bytes or, when the message was deleted meanwhile, nothing.
    private async Task<IReadOnlyList<ChannelAttachmentUpload>> ReadAttachmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        const string sql = $$"""
            SELECT a.id, a.original_file_name, a.kind, a.media_type, a.byte_length,
                   COALESCE(t.provider_tool_name='{{GenerateAudioTool.Name}}' AND a.kind='audio', FALSE)
            FROM message_attachments a
            LEFT JOIN tool_executions t ON t.id=a.source_tool_execution_id AND t.owner_user_id=a.owner_user_id
            WHERE a.owner_user_id=@owner AND a.message_id=@message
            ORDER BY a.ordinal, a.id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("message", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<ChannelAttachmentUpload>();
        long totalBytes = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            var attachmentId = reader.GetGuid(0);
            var fileName = reader.GetString(1);
            var byteLength = reader.GetInt64(4);
            totalBytes = checked(totalBytes + byteLength);
            if (result.Count >= AttachmentLimits.MaxFilesPerTurn
                || totalBytes > AttachmentLimits.MaxTurnBytes)
                throw new ChannelProtocolException(
                    "Outbound channel attachments exceed the delivery limit.");
            result.Add(new(
                fileName, reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), byteLength,
                token => OpenStoredFileAsync(AttachmentContentSql, ownerUserId, attachmentId, messageId, fileName, token),
                reader.GetBoolean(5)));
        }
        return result.AsReadOnly();
    }

    private const string AttachmentContentSql = $"""
        SELECT {AttachmentSql.Content} FROM message_attachments a
        WHERE a.id=@id AND a.owner_user_id=@owner AND a.message_id=@message;
        """;

    private const string GeneratedFileSql = """
        SELECT generated_file FROM channel_outbox
        WHERE id=@id AND owner_user_id=@owner AND generated_file IS NOT NULL;
        """;

    // Streams one stored file from PostgreSQL in its own owner scope, so neither the claim nor the transport holds the
    // whole file: the scope lasts until the stream is disposed.
    private async Task<Stream> OpenStoredFileAsync(
        string sql, Guid ownerUserId, Guid id, Guid? messageId, string fileName, CancellationToken cancellationToken)
    {
        OwnerTransaction? ownerDb = null;
        NpgsqlCommand? command = null;
        NpgsqlDataReader? reader = null;
        try
        {
            ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
            command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("owner", ownerUserId);
            if (messageId is { } message) command.Parameters.AddWithValue("message", message);
            reader = await command.ExecuteReaderAsync(
                CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new ChannelAttachmentUnavailableException(
                    $"The attached file '{fileName}' is no longer stored; this delivery was not dispatched.", retryable: true);
            return new StoredFileStream(await reader.GetStreamAsync(0, cancellationToken), reader, command, ownerDb);
        }
        catch (Exception primary)
        {
            var failure = StoredFileStream.Translate(primary);
            try { await StoredFileStream.DisposeAllAsync(null, reader, command, ownerDb); }
            catch (Exception cleanup) { throw new AggregateException("Reading a stored file and releasing its storage scope failed.", failure, cleanup); }
            if (ReferenceEquals(failure, primary)) throw;
            throw failure;
        }
    }

    // A stored file's content, with the reader and owner scope it is read through. Storage failures surface as the retryable
    // ChannelAttachmentUnavailableException of the ChannelAttachmentUpload contract.
    private sealed class StoredFileStream(Stream content, NpgsqlDataReader reader, NpgsqlCommand command, OwnerTransaction ownerDb)
        : Stream
    {
        private int _disposed;

        internal static Exception Translate(Exception exception) =>
            exception is NpgsqlException or TimeoutException
                ? new ChannelAttachmentUnavailableException(
                    "Harness could not read an attached file from its storage; this delivery was not dispatched.",
                    retryable: true, exception)
                : exception;

        internal static async Task DisposeAllAsync(
            Stream? content, NpgsqlDataReader? reader, NpgsqlCommand? command, OwnerTransaction? ownerDb)
        {
            try
            {
                if (content is not null) await content.DisposeAsync();
                if (reader is not null) await reader.DisposeAsync();
            }
            finally
            {
                try { if (command is not null) await command.DisposeAsync(); }
                finally { if (ownerDb is not null) await ownerDb.DisposeAsync(); }
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return content.Read(buffer, offset, count); }
            catch (Exception exception) when (Translate(exception) is ChannelAttachmentUnavailableException failure) { throw failure; }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try { return await content.ReadAsync(buffer, cancellationToken); }
            catch (Exception exception) when (Translate(exception) is ChannelAttachmentUnavailableException failure) { throw failure; }
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { await DisposeAllAsync(content, reader, command, ownerDb); }
            catch (Exception exception) when (Translate(exception) is ChannelAttachmentUnavailableException failure) { throw failure; }
            finally { GC.SuppressFinalize(this); }
        }

        // The owner scope has only an asynchronous release; callers dispose this stream asynchronously.
        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
            base.Dispose(disposing);
        }
    }

    internal async Task CompleteAsync(
        ChannelOutboxItem item,
        ChannelSendResult result,
        CancellationToken cancellationToken)
    {
        result.Validate();
        if (result.Outcome == ChannelSendOutcome.Deferred)
        {
            await DeferAsync(item, result.Error, DeferredDelay, cancellationToken);
            return;
        }
        if (result.Outcome == ChannelSendOutcome.AccountUnavailable)
        {
            await DeferAsync(item, AccountUnavailableError, AccountUnavailableDelay, cancellationToken);
            return;
        }
        var (status, attemptOutcome, delay) = result.Outcome switch
        {
            ChannelSendOutcome.Sent => ("sent", "sent", TimeSpan.Zero),
            ChannelSendOutcome.Retryable when item.AttemptNumber < 8 =>
                ("queued", "retryable", RetryDelay(item)),
            ChannelSendOutcome.Retryable => ("failed", "failed", TimeSpan.Zero),
            ChannelSendOutcome.Indeterminate => ("indeterminate", "indeterminate", TimeSpan.Zero),
            ChannelSendOutcome.Rejected => ("rejected", "rejected", TimeSpan.Zero),
            _ => ("failed", "failed", TimeSpan.Zero)
        };
        const string sql = """
            WITH changed AS (
            UPDATE channel_outbox
            SET status=@status, available_at=clock_timestamp()+@delay,
                lease_until=NULL, last_error=@error, rejection_code=@code,
                external_message_id=@external_message_id,
                dispatched_at=CASE WHEN @status IN ('sent', 'indeterminate')
                    THEN clock_timestamp() ELSE dispatched_at END,
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='sending' AND attempt_count=@attempt
            RETURNING id, attempt_count
            )
            UPDATE channel_delivery_attempts
            SET outcome=@outcome, error=@error, rejection_code=@code,
                completed_at=clock_timestamp()
            FROM changed
            WHERE outbox_id=changed.id
              AND attempt_number=changed.attempt_count AND outcome='sending';
            """;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("id", item.Id);
            command.Parameters.AddWithValue("owner", item.OwnerUserId);
            command.Parameters.AddWithValue("attempt", item.AttemptNumber);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("outcome", attemptOutcome);
            ChannelInboxStore.AddNullableText(command, "external_message_id", result.ExternalMessageId);
            command.Parameters.AddWithValue("delay", delay);
            ChannelInboxStore.AddNullableText(command, "error", result.Error is null
                ? null : ChannelInboxStore.Bound(result.Error, 1_000));
            command.Parameters.Add("code", NpgsqlDbType.Integer).Value =
                (object?)result.RejectionCode ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (status == "queued") wakeSignal.Signal();
        activityWakeSignal.Signal();
    }

    // A deferred delivery (the media budget busy) is queued again as it was before its claim: its attempt is withdrawn,
    // never counted toward the eight, so a long saturation delays it but cannot fail it. It waits the budget's own retry
    // hint before its next claim, which waits its turn in the budget again.
    internal static readonly TimeSpan DeferredDelay = TimeSpan.FromSeconds(MediaMemoryGate.RetryAfterSeconds);

    // A delivery whose account is not connected is deferred the same way, without using an attempt. Two things end the
    // wait unsent: its route closing (disabling or removing the binding or the account, or a changed bot identity fences
    // it, and route maintenance fails it), and MaximumReplyAge. The account's reconnection releases it at once
    // (ReleaseAccountAsync); the delay only bounds a reconnection that release missed (it raced the deferral, or storage
    // failed), at one claim and one deferral per waiting address per interval. The fixed last_error marks the rows a
    // release may hasten.
    internal static readonly TimeSpan AccountUnavailableDelay = TimeSpan.FromSeconds(30);
    internal const string AccountUnavailableError =
        "The channel account is not connected; this reply is sent, in order, once it reconnects within an hour of the reply.";

    // No reply is sent more than an hour after it was written: the claim fails it instead. Runs keep going while an
    // account is disconnected (a yield_until loop or a job's completion wake in a channel conversation), so without a
    // bound an outage queued their replies without limit and delivered them, days old, in one burst on reconnect. One
    // hour is the horizon the bridge already reconciles across an outage in the other direction: disconnect recovery
    // reads back at most the most recent hour of missed messages.
    internal static readonly TimeSpan MaximumReplyAge = TimeSpan.FromHours(1);
    internal const string StaleReplyError =
        "This reply was not sent: it could not be delivered within an hour of being written, so it would have arrived out of date.";

    private async Task DeferAsync(ChannelOutboxItem item, string? error, TimeSpan delay, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH deferred AS (
                UPDATE channel_outbox
                SET status='queued', attempt_count=attempt_count-1,
                    available_at=clock_timestamp()+@delay, lease_until=NULL, last_error=@error,
                    updated_at=clock_timestamp()
                WHERE id=@id AND owner_user_id=@owner AND status='sending' AND attempt_count=@attempt
                RETURNING id
            )
            DELETE FROM channel_delivery_attempts d
            USING deferred
            WHERE d.outbox_id=deferred.id AND d.attempt_number=@attempt AND d.outcome='sending';
            """;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("id", item.Id);
            command.Parameters.AddWithValue("owner", item.OwnerUserId);
            command.Parameters.AddWithValue("attempt", item.AttemptNumber);
            command.Parameters.AddWithValue("delay", delay);
            ChannelInboxStore.AddNullableText(command, "error", error is null ? null : ChannelInboxStore.Bound(error, 1_000));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        wakeSignal.Signal();
        activityWakeSignal.Signal();
    }

    /// <summary>
    /// The account is connected again: its deliveries deferred while it was not become claimable now rather than after
    /// their delay. Only their availability changes; the claim still keeps each address's order and checks the route.
    /// </summary>
    internal async Task ReleaseAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_outbox
            SET available_at=clock_timestamp(), updated_at=clock_timestamp()
            -- Locked in id order first (the outbox lock order, ExpireSql).
            WHERE id=ANY(ARRAY(SELECT id FROM channel_outbox
                    WHERE owner_user_id=@owner AND account_id=@account_id AND status='queued'
                      AND last_error=@error AND available_at > clock_timestamp()
                    ORDER BY id FOR UPDATE))
              AND status='queued' AND last_error=@error AND available_at > clock_timestamp();
            """;
        var released = 0;
        foreach (var owner in await ChannelOwners.OfConnectionAsync(_connectionString, accountId, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("account_id", accountId);
            command.Parameters.AddWithValue("error", AccountUnavailableError);
            released += await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (released > 0) wakeSignal.Signal();
    }

    private static TimeSpan RetryDelay(ChannelOutboxItem item)
    {
        var baseline = Math.Min(60, 1 << Math.Min(item.AttemptNumber, 6));
        var hash = (uint)item.Id.GetHashCode();
        var jitter = 0.8 + hash % 401 / 1_000d;
        return TimeSpan.FromSeconds(baseline * jitter);
    }

    private sealed record ChannelPresentationSource(
        Guid Id,
        string Content,
        string EventKind,
        string? Disposition,
        Guid? RunId,
        Guid OwnerUserId,
        string? RunStatus,
        int? SourceRunSequence,
        bool IsTerminalAssistant,
        bool ShowThinking,
        bool ShowTokenUsage,
        string? CommandName,
        bool AttachDiff,
        Guid? SourceMessageId);

    internal sealed record ChannelPresentationProjection(
        string Content,
        ChannelMessagePresentation? Presentation);

    private sealed record ContextMetricProjection(
        IReadOnlyList<ChannelPresentationMetric> Metrics,
        string? Footer);

    private readonly record struct ReasoningExcerpt(string Content, bool Truncated);

    internal async Task ApplyRejectionAsync(
        ChannelAccountContext account,
        Guid deliveryId,
        int? code,
        string error,
        string attribution,
        CancellationToken cancellationToken)
    {
        // A heuristic attribution is diagnostic evidence, not authority to
        // overwrite one delivery's terminal outcome. Retain historical labels.
        if (attribution != "exact") return;
        const string sql = """
            WITH changed AS (
            UPDATE channel_outbox
            SET status='rejected', rejection_code=@code,
                rejection_attribution=@attribution, last_error=@error,
                lease_until=NULL,
                dispatched_at=COALESCE(dispatched_at, clock_timestamp()),
                updated_at=clock_timestamp()
            WHERE id=@id AND account_id=@account_id AND owner_user_id=@owner_user_id
              AND status IN ('sending', 'indeterminate')
            RETURNING id, attempt_count
            )
            UPDATE channel_delivery_attempts d
            SET outcome='rejected', error=@error, rejection_code=@code,
                completed_at=COALESCE(completed_at, clock_timestamp())
            FROM changed c
            WHERE d.outbox_id=c.id AND d.attempt_number=c.attempt_count;
            """;
        // The bridge names only the delivery; its owner is among those with a route on this connection,
        // and the row is visible only to its own owner.
        foreach (var owner in await ChannelOwners.OfConnectionAsync(_connectionString, account.Id, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("id", deliveryId);
            command.Parameters.AddWithValue("account_id", account.Id);
            command.Parameters.AddWithValue("owner_user_id", owner);
            command.Parameters.AddWithValue("error", ChannelInboxStore.Bound(error, 1_000));
            command.Parameters.AddWithValue("attribution", attribution);
            command.Parameters.Add("code", NpgsqlDbType.Integer).Value = (object?)code ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        activityWakeSignal.Signal();
    }
}

internal sealed class ChannelOutboxWorker(
    ChannelOutboxStore store,
    ChannelAdapterCatalog adapters,
    ChannelRuntimeTransportCatalog runtimes,
    ChannelTransportWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelOutboxWorker> logger) : BackgroundService
{
    internal const int DispatchConcurrency = 4;
    private static readonly TimeSpan OutcomeRecordingTime = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var inFlight = new HashSet<Task>();
        Exception? operationFailure = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var completed in inFlight.Where(task => task.IsCompleted).ToArray())
                {
                    inFlight.Remove(completed);
                    await completed;
                }
                if (inFlight.Count == DispatchConcurrency)
                {
                    await Task.WhenAny(inFlight);
                    continue;
                }
                ChannelOutboxItem? item;
                try
                {
                    // A single producer keeps idle polling/enrichment unchanged;
                    // only already-claimed network deliveries run concurrently.
                    var owners = await store.ActiveOwnersAsync(stoppingToken);
                    await store.ProjectResponsesAsync(stoppingToken, owners);
                    item = await store.ClaimAsync(stoppingToken, owners);
                }
                catch (Exception exception) when (
                    exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Channel outbox storage failed; retrying");
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }
                if (item is null)
                {
                    await wakeSignal.WaitAsync(wakeSignal.Idle(TimeSpan.FromSeconds(1)), stoppingToken);
                    continue;
                }
                inFlight.Add(DispatchAsync(item, lifetime.Token));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception) { operationFailure = exception; }
        finally
        {
            // No unclaimed work is buffered. Stop and join every claimed send
            // even if cancellation callbacks fail, before retiring their lifetime.
            await OwnedTaskSettlement.CancelAndJoinAsync(lifetime, inFlight, operationFailure);
        }
    }

    private async Task DispatchAsync(ChannelOutboxItem item, CancellationToken stoppingToken)
    {
        try
        {
            ChannelSendResult result;
            try
            {
                var descriptor = adapters.GetDescriptor(item.ChannelType);
                var delivery = descriptor.Supports(
                    ChannelCapabilities.OutboundRichMessages)
                    ? item.Delivery
                    : item.Delivery with { Presentation = null };
                result = delivery.Attachments is { Count: > 0 }
                         && !descriptor.Supports(ChannelCapabilities.OutboundAttachments)
                    ? new(ChannelSendOutcome.Failed,
                        $"Channel adapter '{item.ChannelType}' does not support outbound attachments.")
                    : await runtimes.Resolve(item.ChannelType)
                        .SendAsync(item.AccountId, delivery, stoppingToken);
                result.Validate();
            }
            catch (Exception exception) when (
                exception is UnsupportedChannelTypeException
                    or UnsupportedChannelCapabilityException)
            {
                // Adapter discovery happens before a transport can dispatch.
                result = new(ChannelSendOutcome.Failed, exception.Message);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception,
                        "Channel delivery {DeliveryId} failed locally", item.Id);
                // A transport must explicitly return Retryable only when it knows
                // nothing crossed the wire. An exception provides no such proof.
                result = new(ChannelSendOutcome.Indeterminate, exception.Message);
            }
            // The outcome is known, so a stopping server still records it, for a bounded time: unrecorded, a reply that was
            // sent, or one that never was, would become "delivery unknown" once its lease ends.
            using var recording = new CancellationTokenSource();
            using var bounded = stoppingToken.Register(() => recording.CancelAfter(OutcomeRecordingTime));
            try { await store.CompleteAsync(item, result, recording.Token); }
            catch (Exception exception) when (
                exception is NpgsqlException or TimeoutException or OperationCanceledException)
            {
                // Never redispatch an expired "sending" row: recovery marks it
                // indeterminate because the frame may already be on the wire.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception,
                        "Channel delivery {DeliveryId} outcome could not be persisted; its lease will recover it as indeterminate",
                        item.Id);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { wakeSignal.Signal(); }
    }
}
