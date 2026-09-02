using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed class ChannelMessageMutationService(
    IConfiguration configuration,
    ProviderPluginDescriptorCatalog providerPlugins,
    RunCancellationCoordinator cancellationCoordinator,
    RunSteeringCoordinator steeringCoordinator,
    RunWorkerWakeSignal runWakeSignal,
    ChannelTransportWakeSignal inboxWakeSignal,
    ChannelTypingWakeSignal typingWakeSignal,
    ChannelActivityWakeSignal activityWakeSignal,
    ChannelAttachmentIngressService attachmentIngress,
    ILogger<ChannelMessageMutationService> logger,
    AssistantDeltaBroadcaster broadcaster)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task ReceiveAsync(
        ChannelAccountContext account,
        ChannelMessageMutationEnvelope input,
        CancellationToken cancellationToken)
    {
        input = ChannelMessageMutationContract.Validate(input);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var ownerLock = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner FOR UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner", account.OwnerUserId);
            if (await ownerLock.ExecuteScalarAsync(cancellationToken) is null)
                return;
        }

        var mutationId = Guid.NewGuid();
        const string insertSql = """
            INSERT INTO channel_message_mutations (
                id, owner_user_id, account_id, event_key, kind,
                native_message_id, native_scope_id, native_conversation_id,
                content, attachments)
            VALUES (@id, @owner, @account, @event_key, @kind, @message_id,
                    @scope_id, @conversation_id, @content, @attachments)
            ON CONFLICT (owner_user_id, account_id, event_key) DO NOTHING
            RETURNING id;
            """;
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", mutationId);
            insert.Parameters.AddWithValue("owner", account.OwnerUserId);
            insert.Parameters.AddWithValue("account", account.Id);
            insert.Parameters.AddWithValue("event_key", input.EventKey);
            insert.Parameters.AddWithValue("kind", input.Kind);
            insert.Parameters.AddWithValue("message_id", input.NativeMessageId);
            AddNullableText(insert, "scope_id", input.NativeScopeId);
            insert.Parameters.AddWithValue("conversation_id", input.NativeConversationId);
            AddNullableText(insert, "content", input.Content);
            insert.Parameters.Add("attachments", NpgsqlDbType.Jsonb).Value =
                JsonSerializer.Serialize(input.Attachments);
            if (await insert.ExecuteScalarAsync(cancellationToken) is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return;
            }
        }

        var sources = await ReadSourcesAsync(
            connection, transaction, account, input, cancellationToken);
        if (sources.Count != 1)
        {
            await FinishAsync(connection, transaction, mutationId,
                sources.Count == 0 ? "ignored" : "failed",
                sources.Count == 0 ? "source_not_found" : "ambiguous_source",
                sources.Count == 0 ? null : "More than one native message matched the mutation.",
                null, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var source = await LockRunAsync(
            connection, transaction, account.OwnerUserId, sources[0], cancellationToken);
        Guid? cancelledRunId = null;
        Guid? steeredRunId = null;
        string? steeredReplacement = null;
        IReadOnlyList<ChannelAttachmentReference>? retainedAttachments = null;
        var discardAllAttachments = false;
        var stateChanged = false;
        var disposition = "too_late";
        var mutationStatus = "ignored";

        if (input.Kind == "edit")
        {
            var replacementAttachments = ProjectAttachments(input, source);
            var sourceAttachments = ReadAttachments(source.AttachmentsJson);
            var attachmentsChanged = !sourceAttachments.SequenceEqual(
                replacementAttachments);
            var contentChanged = !string.Equals(
                source.Content, input.Content, StringComparison.Ordinal);
            var sourceIsMutable = source.Status is "received" or "processing"
                                  && source.RunId is null
                                  || source.Status == "admitted"
                                  && source.RunId is not null
                                  && source.RunStatus is "queued" or "running";
            if (sourceIsMutable && !contentChanged && !attachmentsChanged)
            {
                // Cloak exposes no native edit revision and its event lane may
                // redeliver an observation. Compare against authoritative Core
                // state so a duplicate is harmless while B -> C -> B remains valid.
                disposition = "message_edit_no_change";
            }
            else if (source.Status is "received" or "processing" && source.RunId is null)
            {
                await UpdateSourceContentAsync(
                    connection, transaction, source.Id, input.Content!,
                    replacementAttachments, cancellationToken);
                if (attachmentsChanged)
                    retainedAttachments = replacementAttachments;
                disposition = "queued_message_edited";
                mutationStatus = "applied";
            }
            else if (source.Status == "admitted" && source.RunId is { } editRunId
                     && source.RunStatus is "queued" or "running")
            {
                var projected = ProjectContent(input.Content!, source);
                await UpdateAdmittedContentAsync(
                    connection, transaction, source.Id, editRunId,
                    input.Content!, projected, replacementAttachments,
                    cancellationToken);
                stateChanged = true;
                mutationStatus = "applied";
                if (attachmentsChanged)
                {
                    var cancelled = await RunCancellationPersistence.CancelInTransactionAsync(
                        connection, transaction, account.OwnerUserId, editRunId,
                        cancellationToken);
                    if (cancelled is not null)
                    {
                        if (!await RequeueEditedSourceAsync(
                            connection, transaction, source.Id, editRunId,
                            input.Content!, cancellationToken))
                            throw new InvalidOperationException(
                                "Edited channel source could not be returned to its admission queue.");
                        disposition = source.RunStatus == "queued"
                            ? "queued_edit_requeued_for_attachments"
                            : "running_edit_requeued_for_attachments";
                        cancelledRunId = cancelled.StartedAt is null
                            ? null : cancelled.RunId;
                        retainedAttachments = replacementAttachments;
                    }
                }
                else if (source.RunStatus == "queued")
                    disposition = "queued_run_edited";
                else if (source.ProviderType is { } providerType
                         && providerPlugins.TryGet(providerType, out var descriptor)
                         && descriptor.Supports(ProviderCapabilities.RunSteering))
                {
                    disposition = "running_run_steered";
                    steeredRunId = editRunId;
                    steeredReplacement = projected;
                }
                else
                {
                    // Never let an obsolete instruction continue when the
                    // selected provider cannot accept same-turn steering. The
                    // same durable source is then returned to the inbox so its
                    // edited content becomes the next ordered turn.
                    var cancelled = await RunCancellationPersistence.CancelInTransactionAsync(
                        connection, transaction, account.OwnerUserId, editRunId,
                        cancellationToken);
                    if (cancelled is not null)
                    {
                        if (!await RequeueEditedSourceAsync(
                            connection, transaction, source.Id, editRunId,
                            input.Content!, cancellationToken))
                            throw new InvalidOperationException(
                                "Edited channel source could not be returned to its admission queue.");
                        disposition = "running_edit_requeued_unsteerable";
                        cancelledRunId = cancelled.StartedAt is null
                            ? null : cancelled.RunId;
                    }
                }
            }
        }
        else if (source.Status is "received" or "processing" && source.RunId is null)
        {
            const string removeSql = """
                UPDATE channel_inbound_events
                SET status='ignored', disposition='message_deleted', content=NULL,
                    lease_until=NULL, updated_at=clock_timestamp()
                WHERE id=@id AND status IN ('received','processing') AND run_id IS NULL;
                """;
            await using var remove = new NpgsqlCommand(removeSql, connection, transaction);
            remove.Parameters.AddWithValue("id", source.Id);
            if (await remove.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                disposition = "queued_message_deleted";
                mutationStatus = "applied";
                discardAllAttachments = true;
            }
        }
        else if (source.Status == "admitted" && source.RunId is { } deleteRunId
                 && source.RunStatus is "queued" or "running")
        {
            var cancelled = await RunCancellationPersistence.CancelInTransactionAsync(
                connection, transaction, account.OwnerUserId, deleteRunId,
                cancellationToken);
            if (cancelled is not null)
            {
                const string markSql = """
                    UPDATE message_attachments attachment
                    SET message_id=NULL, ordinal=NULL, attached_at=NULL
                    FROM messages message
                    WHERE message.run_id=@run_id AND message.role='user'
                      AND attachment.message_id=message.id;

                    UPDATE channel_inbound_events
                    SET content='[Deleted channel message.]',
                        disposition='message_deleted', updated_at=clock_timestamp()
                    WHERE id=@id;

                    UPDATE messages
                    SET content='[Deleted channel message.]'
                    WHERE run_id=@run_id AND role='user';
                    """;
                await using var mark = new NpgsqlCommand(markSql, connection, transaction);
                mark.Parameters.AddWithValue("id", source.Id);
                mark.Parameters.AddWithValue("run_id", deleteRunId);
                await mark.ExecuteNonQueryAsync(cancellationToken);
                cancelledRunId = cancelled.StartedAt is null ? null : deleteRunId;
                stateChanged = true;
                disposition = source.RunStatus == "queued"
                    ? "queued_run_deleted" : "running_run_deleted";
                mutationStatus = "applied";
                discardAllAttachments = true;
            }
        }

        await FinishAsync(connection, transaction, mutationId, mutationStatus,
            disposition, null, source.Id, source.RunId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (cancelledRunId is { } cancelledId)
            cancellationCoordinator.Cancel(cancelledId);
        if (steeredRunId is { } steeredId)
        {
            var accepted = false;
            using var steeringHandoff =
                new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                accepted = await steeringCoordinator.TrySteerAsync(
                    steeredId, mutationId.ToString("N"),
                    "The user's original channel message was edited while this run was in progress. " +
                    "Treat the following text as the complete replacement for that original instruction " +
                    "and adjust the current work accordingly:\n\n" + steeredReplacement,
                    steeringHandoff.Token);
            }
            catch (Exception)
            {
                // Provider rejection takes the same durable re-admission path
                // as a completion race.
            }
            if (!accepted)
            {
                using var recoveryCommit =
                    new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await RequeueAfterMissedSteerAsync(
                    account.OwnerUserId, source.Id, steeredId, mutationId,
                    input.Content!, recoveryCommit.Token);
            }
        }
        using var cleanupCommit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (discardAllAttachments)
            await DiscardAttachmentsAsync(
                account.OwnerUserId, source.Id,
                Array.Empty<ChannelAttachmentReference>(), cleanupCommit.Token);
        else if (retainedAttachments is not null)
            await DiscardAttachmentsAsync(
                account.OwnerUserId, source.Id, retainedAttachments, cleanupCommit.Token);
        if (stateChanged && source.ConversationId is { } conversationId)
            broadcaster.NotifyDurableStateChanged(account.OwnerUserId, conversationId);
        runWakeSignal.Signal();
        inboxWakeSignal.Signal();
        typingWakeSignal.Signal();
        activityWakeSignal.Signal();
    }

    private static async Task<List<SourceMessage>> ReadSourcesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ChannelAccountContext account,
        ChannelMessageMutationEnvelope input,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT e.id, e.status, e.run_id, e.content,
                   e.native_reply_message_id, e.native_reply_user_id,
                   e.native_reply_content, e.conversation_id,
                   e.native_scope_id, e.native_conversation_id,
                   e.native_thread_id, e.native_attachments::text
            FROM channel_inbound_events e
            WHERE e.owner_user_id=@owner AND e.account_id=@account
              AND e.kind='message' AND e.native_message_id=@message_id
              AND e.native_scope_id IS NOT DISTINCT FROM @scope_id
              AND (e.native_conversation_id=@conversation_id
                   OR e.native_thread_id=@conversation_id)
            ORDER BY e.created_at, e.id
            LIMIT 2
            FOR UPDATE OF e;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", account.OwnerUserId);
        command.Parameters.AddWithValue("account", account.Id);
        command.Parameters.AddWithValue("message_id", input.NativeMessageId);
        AddNullableText(command, "scope_id", input.NativeScopeId);
        command.Parameters.AddWithValue("conversation_id", input.NativeConversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<SourceMessage>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(
                reader.GetGuid(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetString(11),
                null, null));
        return result;
    }

    private static async Task<SourceMessage> LockRunAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        SourceMessage source,
        CancellationToken cancellationToken)
    {
        if (source.RunId is not { } runId) return source;
        const string sql = """
            SELECT r.status, r.provider_type
            FROM runs r
            WHERE r.id=@run_id AND r.owner_user_id=@owner
            FOR UPDATE OF r;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? source with
            {
                RunStatus = reader.GetString(0),
                ProviderType = reader.GetString(1)
            }
            : source;
    }

    private static async Task UpdateSourceContentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid sourceId,
        string content,
        IReadOnlyList<ChannelAttachmentReference> attachments,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_inbound_events
            SET content=@content, native_attachments=@attachments,
                turn_revision=turn_revision + 1,
                disposition='message_edited',
                updated_at=clock_timestamp()
            WHERE id=@id AND status IN ('received','processing') AND run_id IS NULL;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", sourceId);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.Add("attachments", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(attachments);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException(
                "Channel source changed while its edit was being applied.");
    }

    private static async Task UpdateAdmittedContentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid sourceId,
        Guid runId,
        string sourceContent,
        string projectedContent,
        IReadOnlyList<ChannelAttachmentReference> attachments,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_inbound_events
            SET content=@source_content, native_attachments=@attachments,
                disposition='message_edited',
                updated_at=clock_timestamp()
            WHERE id=@source_id AND status='admitted' AND run_id=@run_id;

            UPDATE messages
            SET content=@projected_content
            WHERE run_id=@run_id AND role='user';
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("source_id", sourceId);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("source_content", sourceContent);
        command.Parameters.AddWithValue("projected_content", projectedContent);
        command.Parameters.Add("attachments", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(attachments);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> RequeueEditedSourceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid sourceId,
        Guid cancelledRunId,
        string replacementContent,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH source AS (
                SELECT id
                FROM channel_inbound_events
                WHERE id=@source_id AND status='admitted' AND run_id=@run_id
                  AND content=@content
                FOR UPDATE
            ), unclaimed AS (
                UPDATE message_attachments attachment
                SET message_id=NULL, ordinal=NULL, attached_at=NULL
                FROM messages message, source
                WHERE message.run_id=@run_id AND message.role='user'
                  AND attachment.message_id=message.id
            ), superseded AS (
                UPDATE messages
                SET content='[Superseded by edited channel message.]'
                FROM source
                WHERE run_id=@run_id AND role='user'
            )
            UPDATE channel_inbound_events
            SET status='received', content=@content, run_id=NULL,
                disposition='running_edit_requeued',
                turn_revision=turn_revision + 1,
                available_at=clock_timestamp(), lease_until=NULL, error=NULL,
                updated_at=clock_timestamp()
            WHERE id IN (SELECT id FROM source);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("source_id", sourceId);
        command.Parameters.AddWithValue("run_id", cancelledRunId);
        command.Parameters.AddWithValue("content", replacementContent);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task RequeueAfterMissedSteerAsync(
        Guid ownerUserId,
        Guid sourceId,
        Guid completedRunId,
        Guid mutationId,
        string replacementContent,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var ownerLock = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner FOR UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner", ownerUserId);
            await ownerLock.ExecuteScalarAsync(cancellationToken);
        }
        var requeued = await RequeueEditedSourceAsync(
            connection, transaction, sourceId, completedRunId,
            replacementContent, cancellationToken);
        // A newer edit may have reached this source while provider delivery was
        // being acknowledged. Only cancel the run when this exact replacement
        // still owns the source and was actually returned to the admission queue.
        var cancellation = requeued
            ? await RunCancellationPersistence.CancelInTransactionAsync(
                connection, transaction, ownerUserId, completedRunId,
                cancellationToken)
            : null;
        const string auditSql = """
            UPDATE channel_message_mutations
            SET disposition=@disposition,
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner;
            """;
        await using (var audit = new NpgsqlCommand(auditSql, connection, transaction))
        {
            audit.Parameters.AddWithValue("id", mutationId);
            audit.Parameters.AddWithValue("owner", ownerUserId);
            audit.Parameters.AddWithValue("disposition", requeued
                ? "running_edit_requeued_after_steer_race"
                : "running_edit_superseded_before_steer");
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (cancellation?.StartedAt is not null)
            cancellationCoordinator.Cancel(completedRunId);
    }

    private static string ProjectContent(string content, SourceMessage source)
    {
        if (source.ReplyMessageId is null) return content;
        var identity = $"Native reply to message {source.ReplyMessageId} " +
                       $"from user {source.ReplyUserId}";
        return source.ReplyContent is { } repliedContent
            ? $"[{identity}]\n{repliedContent}\n\n{content}"
            : $"[{identity}; quoted content unavailable]\n\n{content}";
    }

    private static IReadOnlyList<ChannelAttachmentReference> ProjectAttachments(
        ChannelMessageMutationEnvelope input,
        SourceMessage source)
    {
        var address = new ChannelNativeAddress(
            source.NativeScopeId, source.NativeConversationId, source.NativeThreadId);
        return (input.Attachments ?? Array.Empty<ChannelMessageMutationAttachment>())
            .Select(attachment => new ChannelAttachmentReference(
                attachment.NativeId, attachment.FileName, attachment.Kind,
                attachment.MediaType, null, address))
            .ToArray();
    }

    private static IReadOnlyList<ChannelAttachmentReference> ReadAttachments(string json) =>
        JsonSerializer.Deserialize<List<ChannelAttachmentReference>>(json)
        ?? throw new ChannelProtocolException(
            "Stored channel attachment metadata could not be decoded.");

    private async Task DiscardAttachmentsAsync(
        Guid ownerUserId,
        Guid sourceEventId,
        IReadOnlyList<ChannelAttachmentReference> retainedAttachments,
        CancellationToken cancellationToken)
    {
        try
        {
            await attachmentIngress.DiscardExceptAsync(
                ownerUserId, sourceEventId, retainedAttachments, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Storage governance retains the final cleanup boundary.
            logger.LogWarning(exception,
                "Could not discard stale attachments after channel message mutation {EventId}",
                sourceEventId);
        }
    }

    private static async Task FinishAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid mutationId,
        string status,
        string disposition,
        string? error,
        Guid? sourceEventId,
        Guid? runId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_message_mutations
            SET status=@status, disposition=@disposition, error=@error,
                source_event_id=@source_id, run_id=@run_id,
                updated_at=clock_timestamp()
            WHERE id=@id AND status='received';
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", mutationId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("disposition", disposition);
        AddNullableText(command, "error", error);
        command.Parameters.Add("source_id", NpgsqlDbType.Uuid).Value =
            (object?)sourceEventId ?? DBNull.Value;
        command.Parameters.Add("run_id", NpgsqlDbType.Uuid).Value =
            (object?)runId ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddNullableText(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Text).Value = (object?)value ?? DBNull.Value;

    private sealed record SourceMessage(
        Guid Id,
        string Status,
        Guid? RunId,
        string? Content,
        string? ReplyMessageId,
        string? ReplyUserId,
        string? ReplyContent,
        Guid? ConversationId,
        string? NativeScopeId,
        string NativeConversationId,
        string? NativeThreadId,
        string AttachmentsJson,
        string? RunStatus,
        string? ProviderType);
}
