using System.Text.Json;
using System.Text;
using Npgsql;
using NpgsqlTypes;

internal sealed class ChannelMessageMutationService(
    IConfiguration configuration,
    ProviderPluginDescriptorCatalog providerPlugins,
    RunCancellationCoordinator cancellationCoordinator,
    RunSteeringCoordinator steeringCoordinator,
    RunWorkerWakeSignal runWakeSignal,
    ChannelInboxWakeSignal inboxWakeSignal,
    ChannelTypingWakeSignal typingWakeSignal,
    ChannelActivityWakeSignal activityWakeSignal,
    ChannelAttachmentIngressService attachmentIngress,
    ILogger<ChannelMessageMutationService> logger,
    AssistantDeltaBroadcaster broadcaster,
    ChannelChatterNotifier? chatter = null)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private const string SupersededMarker = "[Superseded by edited channel message.]";
    private const string DeletedMarker = "[Deleted channel message.]";
    private const string EditSteeringPreface = "The user's original channel message was edited while this run was in progress. " +
        "Treat the following text as the complete replacement for that original instruction " +
        "and adjust the current work accordingly:\n\n";
    private const string CapacityError = "Channel replacement cannot fit alongside accepted follow-ups and pending event receipts. " +
        "Existing transcript content was preserved; send the revision as a new message.";

    internal async Task ReceiveAsync(
        ChannelAccountContext account,
        ChannelMessageMutationEnvelope input,
        CancellationToken cancellationToken)
    {
        input = ChannelMessageMutationContract.Validate(input);
        // An edit or deletion carries no trusted author, and neither it nor its address chooses an owner: it
        // follows its original message's receipt, whoever holds the address now (spec 10.3). With no such
        // receipt there is nothing it could change and no owner to keep its content for.
        const string stream = "mutation";
        Guid owner;
        await using (var system = await SystemDb.OpenAsync(_connectionString, cancellationToken))
        {
            if (await ChannelRouteAdmission.ReceiptExistsAsync(system, account.Id, stream, input.EventKey, cancellationToken)) return;
            string? rejected = null;
            IReadOnlyList<Guid> owners = [];
            if (await ChannelRouteAdmission.ReadUsableGenerationAsync(system, null, account, cancellationToken) is null)
                rejected = "connection_fenced";
            else
            {
                owners = await ChannelRouteAdmission.ReadSourceOwnersAsync(system, account.Id, input.NativeMessageId, cancellationToken);
                rejected = owners.Count == 0 ? "source_not_found" : owners.Count > 1 ? "ambiguous_source" : null;
            }
            if (rejected is not null)
            {
                await ChannelRouteAdmission.RejectAsync(system, null, account.Id, stream, input.EventKey, input.NativeMessageId,
                    rejected, null, null, cancellationToken);
                return;
            }
            owner = owners[0];
        }
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;

        await using (var ownerLock = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner", owner);
            if (await ownerLock.ExecuteScalarAsync(cancellationToken) is null)
                return;
        }

        var mutationId = Guid.NewGuid();
        var sourceLineage = await ReadSourceLineageAsync(connection, transaction, owner, account.Id, input.NativeMessageId, cancellationToken);
        if (!await ChannelRouteAdmission.InsertReceiptAsync(connection, transaction, mutationId, account.Id, stream, input.EventKey,
                input.NativeMessageId, sourceLineage is null ? "source_not_found" : "admitted", sourceLineage?.Route, sourceLineage?.ConnectionGeneration,
                cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }
        const string insertSql = """
            INSERT INTO channel_message_mutations (
                id, owner_user_id, account_id, event_key, kind,
                native_message_id, native_scope_id, native_conversation_id,
                content, attachments)
            VALUES (@id, @owner, @account, @event_key, @kind, @message_id,
                    @scope_id, @conversation_id, @content, @attachments)
            ON CONFLICT (account_id, event_key) DO NOTHING
            RETURNING id;
            """;
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", mutationId);
            insert.Parameters.AddWithValue("owner", owner);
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
            connection, transaction, owner, account, input, cancellationToken);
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
        // The original's route generation has ended: its input, turn and replies are fenced, and an edit
        // cannot revive them or reach what a later generation admitted.
        if (sourceLineage is null || !await IsSourceCurrentAsync(connection, transaction, sources[0].Id, cancellationToken))
        {
            await FinishAsync(connection, transaction, mutationId, "ignored", "route_fenced", null, null, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var source = await LockRunAsync(
            connection, transaction, owner, sources[0], cancellationToken);
        Guid? cancelledRunId = null;
        Guid? steeredRunId = null;
        ChannelSourceGeneration? steeredGeneration = null;
        string? steeredReplacement = null;
        var cleanupGeneration = new ChannelSourceGeneration(
            owner, account.Id, source.Id, source.MutationRevision);
        IReadOnlyList<ChannelAttachmentReference>? retainedAttachments = null;
        Guid[] releasedContext = [];
        var discardAllAttachments = false;
        var stateChanged = false;
        // An utterance carried by a combined voice turn is final: rewriting or cancelling that turn
        // for one of its utterances would lose the others. So is an answer whose turn also holds the questions and the
        // other answers (ChannelQuestions), which end with it.
        var disposition = source.ComposedAnswer ? "answered_question" : source.SharedRun ? "combined_voice_turn" : "too_late";
        var mutationStatus = "ignored";

        // A message recorded as not addressed to the agent holds text a later turn may carry (ChannelAddressedTurns).
        if (source.Status == "ignored" && source.RunId is null
            && await ChannelAddressedTurns.MutateUnaddressedAsync(connection, transaction, source.Id,
                input.Kind == "edit" ? input.Content : null,
                input.Kind == "edit" ? JsonSerializer.Serialize(ProjectAttachments(input, source)) : null,
                source.MutationRevision, cancellationToken) is { } unaddressed)
        {
            cleanupGeneration = cleanupGeneration with { Revision = unaddressed.Revision };
            disposition = unaddressed.Disposition;
            mutationStatus = "applied";
            // A delete may have re-formed a queued turn's message; the web reads the conversation again.
            stateChanged = input.Kind == "delete";
        }
        else if (input.Kind == "edit")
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
                                  && source.RunId is not null && !source.SharedRun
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
                cleanupGeneration = cleanupGeneration with
                {
                    Revision = await UpdateSourceContentAsync(
                    connection, transaction, source.Id, input.Content!,
                    replacementAttachments, source.MutationRevision, cancellationToken)
                };
                if (attachmentsChanged)
                    retainedAttachments = replacementAttachments;
                disposition = "queued_message_edited";
                mutationStatus = "applied";
            }
            else if (source.Status == "admitted" && source.RunId is { } editRunId && !source.SharedRun
                     && source.RunStatus is "queued" or "running")
            {
                var prefix = ProjectContent(input.Content!, source);
                var oldPrefix = ProjectContent(source.ModelContent!, source);
                var projected = await ProjectWithinBudgetAsync(connection, transaction,
                    editRunId, oldPrefix, prefix, cancellationToken);
                var canSteer = source.ProviderType is { } type
                    && providerPlugins.TryGet(type, out var plugin)
                    && plugin.Supports(ProviderCapabilities.RunSteering);
                var requiresRequeue = attachmentsChanged || source.RunStatus == "running" && !canSteer;
                if (projected is null || requiresRequeue &&
                    await ProjectWithinBudgetAsync(connection, transaction, editRunId,
                        oldPrefix, SupersededMarker, cancellationToken) is null)
                {
                    await FinishAsync(connection, transaction, mutationId, "failed", "replacement_capacity_exceeded",
                        CapacityError, source.Id, source.RunId, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return;
                }
                cleanupGeneration = cleanupGeneration with
                {
                    Revision = await UpdateAdmittedContentAsync(
                    connection, transaction, source.Id, editRunId,
                    input.Content!, projected, replacementAttachments,
                    source.MutationRevision, cancellationToken)
                };
                stateChanged = true;
                mutationStatus = "applied";
                if (attachmentsChanged)
                {
                    var cancelled = await RunCancellationPersistence.CancelInTransactionAsync(
                        connection, transaction, owner, editRunId,
                        cancellationToken);
                    if (cancelled is not null)
                    {
                        if (await RequeueEditedSourceAsync(
                            connection, transaction, source.Id, editRunId,
                            input.Content!, prefix, cleanupGeneration.Revision, cancellationToken) != RequeueResult.Requeued)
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
                else if (canSteer)
                {
                    disposition = "running_run_steered";
                    steeredRunId = editRunId;
                    steeredGeneration = cleanupGeneration;
                    steeredReplacement = projected;
                }
                else
                {
                    // Never let an obsolete instruction continue when the
                    // selected provider cannot accept same-turn steering. The
                    // same durable source is then returned to the inbox so its
                    // edited content becomes the next ordered turn.
                    var cancelled = await RunCancellationPersistence.CancelInTransactionAsync(
                        connection, transaction, owner, editRunId,
                        cancellationToken);
                    if (cancelled is not null)
                    {
                        if (await RequeueEditedSourceAsync(
                            connection, transaction, source.Id, editRunId,
                            input.Content!, prefix, cleanupGeneration.Revision, cancellationToken) != RequeueResult.Requeued)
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
                    voice_others_speaking=NULL, voice_speech_milliseconds=NULL, voice_unstarted_outbox_id=NULL,
                    lease_until=NULL, updated_at=clock_timestamp()
                WHERE id=@id AND status IN ('received','processing') AND run_id IS NULL
                  AND source_mutation_revision=@revision
                RETURNING source_mutation_revision;
                """;
            await using var remove = new NpgsqlCommand(removeSql, connection, transaction);
            remove.Parameters.AddWithValue("id", source.Id);
            remove.Parameters.AddWithValue("revision", source.MutationRevision);
            if (await remove.ExecuteScalarAsync(cancellationToken) is long removedRevision)
            {
                cleanupGeneration = cleanupGeneration with { Revision = removedRevision };
                releasedContext = await ChannelAddressedTurns.ReleaseAsync(connection, transaction, source.Id, cancellationToken);
                disposition = "queued_message_deleted";
                mutationStatus = "applied";
                discardAllAttachments = true;
            }
        }
        else if (source.Status == "admitted" && source.RunId is { } deleteRunId && !source.SharedRun
                 && source.RunStatus is "queued" or "running")
        {
            var cancelled = await RunCancellationPersistence.CancelInTransactionAsync(
                connection, transaction, owner, deleteRunId,
                cancellationToken);
            if (cancelled is not null)
            {
                await ConversationGoals.PauseAfterCancelledTurnAsync(connection, transaction, owner, cancelled.ConversationId,
                    "The message of its last turn was deleted.", cancellationToken);
                var deletedContent = await ProjectWithinBudgetAsync(connection, transaction,
                    deleteRunId, ProjectContent(source.ModelContent!, source), DeletedMarker, cancellationToken);
                if (deletedContent is null)
                {
                    await FinishAsync(connection, transaction, mutationId, "failed", "deletion_capacity_exceeded",
                        "The run was cancelled, but its deletion marker cannot fit alongside accepted follow-ups and pending receipts. Existing transcript content and attachments were preserved.",
                        source.Id, source.RunId, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    if (cancelled.StartedAt is not null) cancellationCoordinator.Cancel(deleteRunId);
                    broadcaster.NotifyDurableStateChanged(owner, source.ConversationId!.Value);
                    return;
                }
                const string markSql = """
                    UPDATE message_attachments attachment
                    SET message_id=NULL, ordinal=NULL, attached_at=NULL
                    FROM messages message
                    WHERE message.run_id=@run_id AND message.role='user'
                      AND attachment.message_id=message.id;

                    UPDATE channel_inbound_events
                    SET content=@deleted_marker, voice_others_speaking=NULL, voice_speech_milliseconds=NULL, voice_unstarted_outbox_id=NULL,
                        disposition='message_deleted', updated_at=clock_timestamp()
                    WHERE id=@id AND source_mutation_revision=@revision
                    RETURNING source_mutation_revision;

                    UPDATE messages
                    SET content=@deleted_content
                    WHERE run_id=@run_id AND role='user';

                    -- Boundary steering and attachment manifests of this input were recorded as sent.
                    DELETE FROM context_injections WHERE run_id=@run_id;
                    """;
                await using var mark = new NpgsqlCommand(markSql, connection, transaction);
                mark.Parameters.AddWithValue("id", source.Id);
                mark.Parameters.AddWithValue("revision", source.MutationRevision);
                mark.Parameters.AddWithValue("run_id", deleteRunId);
                mark.Parameters.AddWithValue("deleted_content", deletedContent);
                mark.Parameters.AddWithValue("deleted_marker", DeletedMarker);
                cleanupGeneration = cleanupGeneration with
                {
                    Revision = (long)(await mark.ExecuteScalarAsync(cancellationToken)
                        ?? throw new InvalidOperationException("Channel deletion source changed before publication."))
                };
                cancelledRunId = cancelled.StartedAt is null ? null : deleteRunId;
                releasedContext = await ChannelAddressedTurns.ReleaseAsync(connection, transaction, source.Id, cancellationToken);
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
        // Provider steering and file cleanup follow: no connection stays open across them.
        await ownerDb.DisposeAsync();

        if (cancelledRunId is { } cancelledId)
            cancellationCoordinator.Cancel(cancelledId);
        // Announced now, not after the steering handoff (up to 15 s) and file cleanup (up to 10 s) below: they would
        // delay it, and a failure in either would withhold it from open streams and the workers.
        AnnounceCommitted(owner, stateChanged ? source.ConversationId : null);
        if (mutationStatus == "applied" && chatter is not null)
            await chatter.AnnounceMutationAsync(owner, [source.Id, .. releasedContext], source.HistoricalChatterConversationId,
                CancellationToken.None);
        if (steeredRunId is { } steeredId && steeredGeneration is { } generation)
        {
            var accepted = false;
            using var steeringHandoff =
                new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                accepted = await IsCurrentGenerationAsync(generation, steeringHandoff.Token)
                    && await steeringCoordinator.TrySteerSourceReplacementAsync(
                    steeredId, mutationId.ToString("N"),
                    EditSteeringPreface + steeredReplacement,
                    generation.EventId, generation.Revision, steeringHandoff.Token);
            }
            catch (Exception exception)
            {
                // Provider rejection takes the same durable re-admission path
                // as a completion race; the cause is kept for diagnosis.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception,
                        "Steering the edit of channel message {EventId} into run {RunId} failed; it is re-admitted instead",
                        generation.EventId, steeredId);
            }
            if (!accepted)
            {
                using var recoveryCommit =
                    new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await RequeueAfterMissedSteerAsync(
                    generation, steeredId, mutationId,
                    input.Content!, ProjectContent(input.Content!, source), recoveryCommit.Token);
                // Its own commit: the run cancelled and the edit returned to the inbox, or a newer edit kept.
                AnnounceCommitted(owner, source.ConversationId);
            }
            else if (source.ConversationId is { } steeredConversation)
            {
                new ContextInjectionRecorder(_connectionString, owner, steeredConversation, steeredId, logger).CaptureWireText(
                    new("steering", "Channel edit preface", "native_steer", EditSteeringPreface.TrimEnd(), "after"));
            }
        }
        using var cleanupCommit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (discardAllAttachments)
            await DiscardAttachmentsAsync(
                cleanupGeneration,
                Array.Empty<ChannelAttachmentReference>(), cleanupCommit.Token);
        else if (retainedAttachments is not null)
            await DiscardAttachmentsAsync(
                cleanupGeneration, retainedAttachments, cleanupCommit.Token);
    }

    // After a commit of this mutation: the conversation's streams and workers learn of a transcript change, and the
    // channel workers of a changed inbox, run or typing state.
    private void AnnounceCommitted(Guid owner, Guid? changedConversation)
    {
        if (changedConversation is { } conversationId)
            broadcaster.NotifyDurableStateChanged(owner, conversationId);
        runWakeSignal.Signal();
        inboxWakeSignal.Signal();
        typingWakeSignal.Signal();
        activityWakeSignal.Signal();
    }

    private sealed record SourceLineage(ChannelRoute Route, long? ConnectionGeneration);

    private static async Task<SourceLineage?> ReadSourceLineageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid account, string nativeMessageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT binding_id, route_generation, connection_generation, created_at FROM channel_event_receipts
            WHERE account_id=@account AND native_message_id=@message AND stream='inbound'
              AND disposition='admitted' AND owner_user_id=@owner
            ORDER BY created_at, id LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("message", nativeMessageId);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(new(reader.GetGuid(0), owner, reader.GetInt64(1), reader.GetDateTime(3), true), reader.GetInt64(2))
            : null;
    }

    private static async Task<bool> IsSourceCurrentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid source, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT harness_channel_lineage_current(binding_id, route_generation, connection_generation) FROM channel_inbound_events WHERE id=@id",
            connection, transaction);
        command.Parameters.AddWithValue("id", source);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<List<SourceMessage>> ReadSourcesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid owner,
        ChannelAccountContext account,
        ChannelMessageMutationEnvelope input,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT e.id, e.status, e.run_id, e.content,
                   e.native_reply_message_id, e.native_reply_user_id,
                   e.native_reply_content, e.conversation_id,
                   e.native_scope_id, e.native_conversation_id,
                   e.native_thread_id, e.native_attachments::text, e.source_mutation_revision,
                   e.sender_label, e.reply_label, h.conversation_id, COALESCE(e.content_markup, e.content)
            FROM channel_inbound_events e
            LEFT JOIN channel_chatter_history h ON h.event_id=e.id AND h.owner_user_id=e.owner_user_id AND NOT h.retired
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
        command.Parameters.AddWithValue("owner", owner);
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
                null, null, reader.GetInt64(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14),
                HistoricalChatterConversationId: reader.IsDBNull(15) ? null : reader.GetGuid(15),
                ModelContent: reader.IsDBNull(16) ? null : reader.GetString(16)));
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
            SELECT r.status, r.provider_type,
                   EXISTS (SELECT 1 FROM channel_inbound_events other
                       WHERE other.run_id=r.id AND other.owner_user_id=r.owner_user_id AND other.id<>@source),
                   r.request_answer_to_question_id IS NOT NULL AND EXISTS (SELECT 1 FROM messages asked
                       WHERE asked.run_id=r.id AND asked.role='user' AND asked.run_sequence=0 AND NOT starts_with(asked.content, @projected))
            FROM runs r
            WHERE r.id=@run_id AND r.owner_user_id=@owner
            FOR UPDATE OF r;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("source", source.Id);
        command.Parameters.AddWithValue("projected", ProjectContent(source.ModelContent ?? "", source));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? source with
            {
                RunStatus = reader.GetString(0),
                ProviderType = reader.IsDBNull(1) ? null : reader.GetString(1),
                SharedRun = reader.GetBoolean(2) || reader.GetBoolean(3),
                ComposedAnswer = reader.GetBoolean(3) && !reader.GetBoolean(2)
            }
            : source;
    }

    private static async Task<long> UpdateSourceContentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid sourceId,
        string content,
        IReadOnlyList<ChannelAttachmentReference> attachments,
        long mutationRevision,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_inbound_events
            SET content=@content, native_attachments=@attachments,
                voice_others_speaking=NULL, voice_speech_milliseconds=NULL, voice_unstarted_outbox_id=NULL,
                turn_revision=turn_revision + 1,
                disposition='message_edited',
                updated_at=clock_timestamp()
            WHERE id=@id AND status IN ('received','processing') AND run_id IS NULL
              AND source_mutation_revision=@revision
            RETURNING source_mutation_revision;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", sourceId);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("revision", mutationRevision);
        command.Parameters.Add("attachments", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(attachments);
        return (long)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Channel source changed while its edit was being applied."));
    }

    private static async Task<long> UpdateAdmittedContentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid sourceId,
        Guid runId,
        string sourceContent,
        string projectedContent,
        IReadOnlyList<ChannelAttachmentReference> attachments,
        long mutationRevision,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH changed AS (UPDATE channel_inbound_events
            SET content=@source_content, native_attachments=@attachments,
                voice_others_speaking=NULL, voice_speech_milliseconds=NULL, voice_unstarted_outbox_id=NULL,
                disposition='message_edited',
                updated_at=clock_timestamp()
            WHERE id=@source_id AND status='admitted' AND run_id=@run_id
              AND source_mutation_revision=@revision
            RETURNING source_mutation_revision), projected AS (UPDATE messages
            SET content=@projected_content
            FROM changed WHERE run_id=@run_id AND role='user'
            RETURNING id)
            SELECT source_mutation_revision FROM changed WHERE EXISTS(SELECT 1 FROM projected);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("source_id", sourceId);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("source_content", sourceContent);
        command.Parameters.AddWithValue("projected_content", projectedContent);
        command.Parameters.AddWithValue("revision", mutationRevision);
        command.Parameters.Add("attachments", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(attachments);
        return (long)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Channel source changed while its admitted edit was being applied."));
    }

    private enum RequeueResult { Requeued, Superseded, CapacityExceeded }

    private static async Task<RequeueResult> RequeueEditedSourceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid sourceId,
        Guid cancelledRunId,
        string replacementContent,
        string projectedPrefix,
        long mutationRevision,
        CancellationToken cancellationToken)
    {
        // Recovery can race receipt acknowledgements after the provider handoff.
        // Fence the canonical content and every pending reservation with the run lock.
        await using (var runLock = new NpgsqlCommand("SELECT id FROM runs WHERE id=@run FOR UPDATE", connection, transaction))
        {
            runLock.Parameters.AddWithValue("run", cancelledRunId);
            await runLock.ExecuteScalarAsync(cancellationToken);
        }
        await using (var current = new NpgsqlCommand("SELECT 1 FROM channel_inbound_events WHERE id=@source AND status='admitted' AND run_id=@run AND content=@content AND source_mutation_revision=@revision", connection, transaction))
        {
            current.Parameters.AddWithValue("source", sourceId);
            current.Parameters.AddWithValue("run", cancelledRunId);
            current.Parameters.AddWithValue("content", replacementContent);
            current.Parameters.AddWithValue("revision", mutationRevision);
            if (await current.ExecuteScalarAsync(cancellationToken) is null) return RequeueResult.Superseded;
        }
        var supersededContent = await ProjectWithinBudgetAsync(connection, transaction,
            cancelledRunId, projectedPrefix, SupersededMarker, cancellationToken);
        if (supersededContent is null) return RequeueResult.CapacityExceeded;
        const string sql = """
            WITH source AS (
                SELECT id
                FROM channel_inbound_events
                WHERE id=@source_id AND status='admitted' AND run_id=@run_id
                  AND content=@content
                  AND source_mutation_revision=@revision
                FOR UPDATE
            ), unclaimed AS (
                UPDATE message_attachments attachment
                SET message_id=NULL, ordinal=NULL, attached_at=NULL
                FROM messages message, source
                WHERE message.run_id=@run_id AND message.role='user'
                  AND attachment.message_id=message.id
            ), superseded AS (
                UPDATE messages
                SET content=@superseded_content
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
        command.Parameters.AddWithValue("superseded_content", supersededContent);
        command.Parameters.AddWithValue("revision", mutationRevision);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1
            ? RequeueResult.Requeued : RequeueResult.Superseded;
    }

    private async Task RequeueAfterMissedSteerAsync(
        ChannelSourceGeneration generation,
        Guid completedRunId,
        Guid mutationId,
        string replacementContent,
        string projectedPrefix,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, generation.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var ownerLock = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner", generation.OwnerUserId);
            await ownerLock.ExecuteScalarAsync(cancellationToken);
        }
        var requeued = await generation.TryLockAsync(connection, transaction, cancellationToken)
            ? await RequeueEditedSourceAsync(
                connection, transaction, generation.EventId, completedRunId,
                replacementContent, projectedPrefix, generation.Revision, cancellationToken)
            : RequeueResult.Superseded;
        // A newer edit may have reached this source during provider handoff.
        // Cancel only while this exact replacement still owns the source, including
        // a capacity failure that prevented its re-admission after missed steering.
        var cancellation = requeued != RequeueResult.Superseded
            ? await RunCancellationPersistence.CancelInTransactionAsync(
                connection, transaction, generation.OwnerUserId, completedRunId,
                cancellationToken)
            : null;
        const string auditSql = """
            UPDATE channel_message_mutations
            SET disposition=@disposition, status=CASE WHEN @capacity_failed THEN 'failed' ELSE status END,
                error=CASE WHEN @capacity_failed THEN @error ELSE error END,
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner;
            """;
        await using (var audit = new NpgsqlCommand(auditSql, connection, transaction))
        {
            audit.Parameters.AddWithValue("id", mutationId);
            audit.Parameters.AddWithValue("owner", generation.OwnerUserId);
            audit.Parameters.AddWithValue("capacity_failed", requeued == RequeueResult.CapacityExceeded);
            audit.Parameters.AddWithValue("error", CapacityError);
            audit.Parameters.AddWithValue("disposition", requeued == RequeueResult.CapacityExceeded ? "supersession_capacity_exceeded" : requeued == RequeueResult.Requeued
                ? "running_edit_requeued_after_steer_race"
                : "running_edit_superseded_before_steer");
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (cancellation?.StartedAt is not null)
            cancellationCoordinator.Cancel(completedRunId);
    }

    private static async Task<string?> ProjectWithinBudgetAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        string oldPrefix, string newPrefix, CancellationToken token)
    {
        // Receipt acknowledgements append under this row lock without taking the
        // run lock. Lock first, then read a fresh snapshot of content and reservations.
        await using (var messageLock = new NpgsqlCommand("SELECT id FROM messages WHERE run_id=@run AND role='user' FOR UPDATE", connection, transaction))
        {
            messageLock.Parameters.AddWithValue("run", runId);
            await messageLock.ExecuteScalarAsync(token);
        }
        var budget = await ConversationWakeStore.ReadSteeringBudgetAsync(connection, transaction, runId, null, token);
        // An addressed turn's message begins with the context it carries; the source's own text follows it.
        var lead = ChannelAddressedTurns.ContextLead(budget.Content, oldPrefix)
            ?? throw new InvalidOperationException("Channel source no longer matches its canonical user-message prefix.");
        var occupied = budget.OccupiedBytes - Encoding.UTF8.GetByteCount(oldPrefix)
            + Encoding.UTF8.GetByteCount(newPrefix);
        return occupied <= ConversationWakeStore.MaximumMessageBytes
            ? lead + newPrefix + budget.Content[(lead.Length + oldPrefix.Length)..] : null;
    }

    // An admitted source keeps the sender and reply labels decided at its admission
    // (ChannelSenderLabel, ChannelReplyLabel); one admitted before reply names existed has no
    // reply label and keeps its earlier reply header, which its stored turn starts with.
    private static string ProjectContent(string content, SourceMessage source) =>
        ChannelInboundContent.Project(content, source.SenderLabel, source.ReplyMessageId, source.ReplyUserId,
            source.ReplyContent, source.ReplyLabel);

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
        ChannelSourceGeneration generation,
        IReadOnlyList<ChannelAttachmentReference> retainedAttachments,
        CancellationToken cancellationToken)
    {
        try
        {
            await attachmentIngress.DiscardExceptAsync(
                generation, retainedAttachments, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Storage governance retains the final cleanup boundary.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Could not discard stale attachments after channel message mutation {EventId}",
                    generation.EventId);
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
        string? ProviderType,
        long MutationRevision,
        string? SenderLabel,
        string? ReplyLabel,
        // The admitted run also carries other inbound events: a combined voice turn
        // (ChannelVoiceCoalescing), whose user message no per-message rewrite can express.
        bool SharedRun = false,
        Guid? HistoricalChatterConversationId = null,
        // What the admitted user message was projected from: a voice transcript's emphasis markup, else Content.
        string? ModelContent = null,
        // The run's message is the whole answer to an ask_user call, which this message only completed.
        bool ComposedAnswer = false);

    private async Task<bool> IsCurrentGenerationAsync(ChannelSourceGeneration generation, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, generation.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var current = await generation.TryLockAsync(connection, transaction, token);
        await transaction.CommitAsync(token);
        return current;
    }
}
