using Npgsql;

internal sealed record ProviderDeletionPreview(
    Guid ProviderId, string ProviderName, long ConversationCount,
    string[] DefaultRoles, bool ActiveWork,
    Guid? ReplacementProviderId, string? ReplacementProviderName,
    string? ReplacementModel, string? Blocker);

internal static class ProviderDeletion
{
    internal static async Task<IResult> PreviewAsync(
        Guid providerId, IConfiguration configuration, CurrentIdentity identity,
        ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres"), identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var preview = await ReadPreviewAsync(connection, null, identity.User.Id,
            providerId, plugins, cancellationToken);
        return preview is null ? Results.NotFound() : Results.Ok(preview);
    }

    internal static async Task<IResult> DeleteAsync(
        Guid providerId, IConfiguration configuration, CurrentIdentity identity,
        ProviderPluginDescriptorCatalog plugins, AssistantDeltaBroadcaster broadcaster,
        CancellationToken cancellationToken, long? expectedConversationCount = null,
        Guid? expectedReplacementProviderId = null, string? expectedReplacementModel = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres"), identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        try
        {
            await using (var owner = Command("SELECT id FROM users WHERE id=@owner FOR UPDATE",
                connection, transaction, identity.User.Id, providerId))
                await owner.ExecuteScalarAsync(cancellationToken);

            // Other writers can lock a job or binding before the owner. Never wait
            // on those rows while holding the owner lock: return a retryable conflict.
            const string lockSql = """
                SELECT j.id FROM cron_jobs j
                JOIN conversations c ON c.id=j.conversation_id AND c.owner_user_id=j.owner_user_id
                WHERE c.owner_user_id=@owner AND c.provider_id=@id
                ORDER BY j.id FOR UPDATE OF j NOWAIT;
                SELECT b.id FROM channel_bindings b
                JOIN conversations c ON c.id=b.conversation_id AND c.owner_user_id=b.owner_user_id
                WHERE c.owner_user_id=@owner AND c.provider_id=@id
                ORDER BY b.id FOR UPDATE OF b NOWAIT;
                SELECT id FROM conversations
                WHERE owner_user_id=@owner AND provider_id=@id
                ORDER BY id FOR UPDATE NOWAIT;
                SELECT id FROM projects
                WHERE owner_user_id=@owner AND default_provider_id=@id
                ORDER BY id FOR UPDATE NOWAIT;
                """;
            var conversations = new List<Guid>();
            await using (var locked = Command(lockSql, connection, transaction, identity.User.Id, providerId))
            {
                await using var reader = await locked.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) { }
                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) { }
                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) conversations.Add(reader.GetGuid(0));
                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) { }
            }

            var preview = await ReadPreviewAsync(connection, transaction, identity.User.Id,
                providerId, plugins, cancellationToken);
            if (preview is null) return Results.NotFound();
            if (preview.Blocker is not null) return Results.Conflict(new { error = preview.Blocker });
            if (expectedConversationCount is not null
                && (expectedConversationCount != preview.ConversationCount
                    || preview.ConversationCount > 0
                        && (expectedReplacementProviderId != preview.ReplacementProviderId
                            || expectedReplacementModel != preview.ReplacementModel)))
                return Results.Conflict(new
                {
                    error = "Provider removal details changed. Review the updated preview and confirm again."
                });

            if (conversations.Count > 0)
            {
                const string migrateSql = """
                    UPDATE cron_jobs SET revision=revision+1, updated_at=clock_timestamp()
                    WHERE owner_user_id=@owner AND conversation_id=ANY(@conversations);
                    UPDATE channel_bindings SET revision=revision+1, updated_at=clock_timestamp()
                    WHERE owner_user_id=@owner AND conversation_id=ANY(@conversations);
                    UPDATE conversations
                    SET provider_id=@replacement, selected_model=@model, reasoning_effort=NULL
                    WHERE owner_user_id=@owner AND id=ANY(@conversations);
                    """;
                await using var migrate = Command(migrateSql, connection, transaction, identity.User.Id, providerId);
                migrate.Parameters.AddWithValue("conversations", conversations.ToArray());
                migrate.Parameters.AddWithValue("replacement", preview.ReplacementProviderId!.Value);
                migrate.Parameters.AddWithValue("model", preview.ReplacementModel!);
                await migrate.ExecuteNonQueryAsync(cancellationToken);
            }

            // A project's default model belongs to its default provider (projects CHECK),
            // so the provider's ON DELETE SET NULL alone would violate it: clear both.
            await using (var unpin = Command("""
                UPDATE projects SET default_provider_id=NULL, default_model=NULL,
                    revision=revision+1, updated_at=clock_timestamp()
                WHERE owner_user_id=@owner AND default_provider_id=@id;
                """, connection, transaction, identity.User.Id, providerId))
                await unpin.ExecuteNonQueryAsync(cancellationToken);

            // Historical snapshot identifiers are provenance, not live selections.
            // Delete only registry configuration; never alter historical snapshots.
            await using (var delete = Command("""
                WITH deleted AS (
                    DELETE FROM providers WHERE id=@id AND owner_user_id=@owner
                    RETURNING display_order)
                UPDATE providers SET display_order=display_order-1
                WHERE owner_user_id=@owner AND display_order > (SELECT display_order FROM deleted);
                """, connection, transaction, identity.User.Id, providerId))
                await delete.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            foreach (var conversationId in conversations)
                broadcaster.NotifyDurableStateChanged(identity.User.Id, conversationId);
            return Results.NoContent();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return Results.Conflict(new
            {
                error = "Affected settings or conversations are currently changing. Try removing the provider again."
            });
        }
    }

    private static async Task<ProviderDeletionPreview?> ReadPreviewAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid ownerId,
        Guid providerId, ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.name,
                (SELECT count(*) FROM conversations c WHERE c.owner_user_id=@owner AND c.provider_id=p.id),
                array_remove(ARRAY[
                    CASE WHEN d.default_chat_provider_id=p.id THEN 'Chat' END,
                    CASE WHEN d.default_goal_ledger_provider_id=p.id THEN 'Goal ledger' END,
                    CASE WHEN d.default_skill_learning_provider_id=p.id THEN 'Skill learning' END,
                    CASE WHEN d.default_compaction_provider_id=p.id THEN 'Compaction' END,
                    CASE WHEN d.default_memory_curator_provider_id=p.id THEN 'Memory curator' END,
                    CASE WHEN d.default_embedding_provider_id=p.id THEN 'Embeddings' END,
                    CASE WHEN d.default_speech_to_text_provider_id=p.id THEN 'Speech to text' END,
                    CASE WHEN d.default_text_to_speech_provider_id=p.id THEN 'Text to speech' END,
                    CASE WHEN d.default_image_generation_provider_id=p.id THEN 'Image generation' END], NULL),
                replacement.id, replacement.name, replacement.model, replacement.enabled, replacement.type,
                EXISTS (SELECT 1 FROM runs r WHERE r.owner_user_id=@owner
                    AND r.status IN ('queued','running') AND (r.provider_id=p.id OR EXISTS (
                        SELECT 1 FROM conversations c WHERE c.id=r.conversation_id AND c.provider_id=p.id)))
                OR EXISTS (SELECT 1 FROM exec_jobs e WHERE e.owner_user_id=@owner
                    AND (e.status IN ('queued','running')
                        OR (e.started_at IS NOT NULL AND e.process_settled_at IS NULL)) AND (EXISTS (
                        SELECT 1 FROM conversations c WHERE c.id=e.conversation_id AND c.provider_id=p.id)
                    OR EXISTS (SELECT 1 FROM runs r WHERE r.id=e.originating_run_id AND r.provider_id=p.id)))
                OR EXISTS (SELECT 1 FROM conversation_compactions cc WHERE cc.owner_user_id=@owner
                    AND cc.status='pending' AND (cc.provider_id=p.id OR EXISTS (
                        SELECT 1 FROM conversations c WHERE c.id=cc.conversation_id AND c.provider_id=p.id)))
                -- A started side question older than SideQuestionService.StaleAfter is no longer in flight.
                OR EXISTS (SELECT 1 FROM side_question_calls side WHERE side.owner_user_id=@owner
                    AND side.provider_id=p.id AND side.status='started'
                    AND side.created_at > clock_timestamp() - interval '5 minutes')
                OR EXISTS (SELECT 1 FROM skill_learning_calls call
                    INNER JOIN skill_learning_jobs job ON job.id=call.job_id
                    INNER JOIN execution_scopes scope ON scope.id=job.scope_id
                    WHERE scope.owner_user_id=@owner AND call.provider_id=p.id AND call.status='started')
                OR EXISTS (SELECT 1 FROM conversation_goal_ledger_updates gl WHERE gl.owner_user_id=@owner
                    AND gl.status='pending' AND (gl.provider_id=p.id OR EXISTS (
                        SELECT 1 FROM conversations c WHERE c.id=gl.conversation_id AND c.provider_id=p.id)
                        OR EXISTS(SELECT 1 FROM jsonb_array_elements(gl.summary_requests) summary
                            WHERE summary->>'state'='running' AND summary->>'providerId'=p.id::text)))
            FROM providers p
            LEFT JOIN provider_defaults d ON d.owner_user_id=p.owner_user_id
            LEFT JOIN providers replacement ON replacement.id=d.default_chat_provider_id
                AND replacement.owner_user_id=p.owner_user_id
            WHERE p.id=@id AND p.owner_user_id=@owner;
            """;
        await using var command = Command(sql, connection, transaction, ownerId, providerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var roles = reader.GetFieldValue<string[]>(2);
        var count = reader.GetInt64(1);
        Guid? replacementId = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        var active = reader.GetBoolean(8);
        var eligible = replacementId is not null && replacementId != providerId
            && reader.GetBoolean(6) && plugins.TryGet(reader.GetString(7), out var plugin)
            && plugin.Supports(ProviderPurpose.Chat);
        var blocker = roles.Length > 0
            ? $"Choose a different default provider for these roles before removal: {string.Join(", ", roles)}."
            : active ? "This provider or its conversations have queued or running work. Finish or cancel that work before removal."
            : count > 0 && !eligible ? "Choose an enabled default chat provider before removing this provider's conversation selections."
            : null;
        return new(providerId, reader.GetString(0), count, roles, active,
            replacementId, reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), blocker);
    }

    private static NpgsqlCommand Command(string sql, NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid ownerId, Guid providerId)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("id", providerId);
        return command;
    }
}
