using Npgsql;

internal sealed record ProviderDeletionPreview(
    Guid ProviderId, string ProviderName, long ConversationCount,
    string[] DefaultRoles, bool ActiveWork,
    Guid? ReplacementProviderId, string? ReplacementProviderName,
    string? ReplacementModel, string? Blocker,
    // Shared providers only, and only as counts: how many accounts and which kinds of selection a removal touches.
    string Scope = ProviderScope.Personal, long AffectedOwners = 0, long ProjectCount = 0, long PersonalPreferenceCount = 0,
    bool Retiring = false, long OwnersPending = 0);

/// <summary>
/// Removal of a provider record, by its fixed scope (spec 9.2.4). A personal provider touches only its owner, in one
/// transaction. A shared one is fenced in one instance transaction, which stops new references and dispatch, then visits
/// every affected owner in that owner's own bounded transaction with the replacement an Administrator approved, and goes
/// once no owner depends on it. The durable row lets a worker finish what a request began.
/// </summary>
internal static class ProviderDeletion
{
    internal const int ConversationsPerOwnerTransaction = 200;
    private const string BusyMessage = "Affected settings or conversations are currently changing. Try removing the provider again.";

    internal static async Task<IResult> PreviewAsync(
        Guid providerId, IConfiguration configuration, CurrentIdentity identity,
        ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var scope = await ReadScopeAsync(connectionString, identity.User.Id, providerId, cancellationToken);
        if (scope is null) return ProviderGone();
        if (scope is { Owner: null } && identity.User.Role != AccountRoles.Administrator) return AdministratorRequired();
        if (scope.Owner is null)
            return await ReadSharedPreviewAsync(connectionString, providerId, plugins, cancellationToken) is { } shared
                ? Results.Ok(shared) : ProviderGone();
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, identity.User.Id, cancellationToken);
        var preview = await ReadPersonalPreviewAsync(ownerDb.Connection, null, identity.User.Id, providerId, plugins, cancellationToken);
        return preview is null ? ProviderGone() : Results.Ok(preview);
    }

    internal static async Task<IResult> DeleteAsync(
        Guid providerId, IConfiguration configuration, CurrentIdentity identity,
        ProviderPluginDescriptorCatalog plugins, AssistantDeltaBroadcaster broadcaster,
        ProviderRetirementProcessor retirements, CancellationToken cancellationToken, long? expectedConversationCount = null,
        Guid? expectedReplacementProviderId = null, string? expectedReplacementModel = null)
    {
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var scope = await ReadScopeAsync(connectionString, identity.User.Id, providerId, cancellationToken);
        if (scope is null) return ProviderGone();
        if (scope.Owner is not null)
            return await DeletePersonalAsync(providerId, connectionString, identity.User.Id, plugins, broadcaster, cancellationToken,
                expectedConversationCount, expectedReplacementProviderId, expectedReplacementModel);
        if (identity.User.Role != AccountRoles.Administrator) return AdministratorRequired();

        // Another removal finished after the scope read: the truth is that the provider is gone, whatever this
        // request expected (its expectations describe a provider that no longer exists, not changed details).
        if (await ReadSharedPreviewAsync(connectionString, providerId, plugins, cancellationToken) is not { } preview)
            return ProviderGone();
        // Active work only delays a shared removal: an Administrator cannot finish another account's work, and the fence
        // stops new work now. A missing default role or replacement needs the Administrator first.
        if (preview.DefaultRoles.Length > 0 || preview.ConversationCount > 0 && preview.ReplacementProviderId is null)
            return Results.Conflict(new { error = preview.Blocker });
        if (expectedConversationCount is not null
            && (expectedConversationCount != preview.ConversationCount
                || preview.ConversationCount > 0
                    && (expectedReplacementProviderId != preview.ReplacementProviderId
                        || expectedReplacementModel != preview.ReplacementModel)))
            // The counts also change when the other removal finishes while this preview visits the accounts.
            return await ReadScopeAsync(connectionString, identity.User.Id, providerId, cancellationToken) is null
                ? ProviderGone()
                : Results.Conflict(new { error = "Provider removal details changed. Review the updated preview and confirm again." });
        switch (await FenceSharedAsync(connectionString, providerId, identity.User.Id, preview, cancellationToken))
        {
            case SharedFence.DefaultRolesChanged:
                return Results.Conflict(new { error = "This provider's default roles changed. Review the updated preview and confirm again." });
            // Another removal finished between this request's reads and its fence.
            case SharedFence.ProviderGone:
                return ProviderGone();
        }

        var outcome = await retirements.ProcessAsync(providerId, cancellationToken);
        return outcome.Completed
            ? Results.NoContent()
            : Results.Accepted($"/api/providers/{providerId}/deletion-preview", new { status = "retiring", ownersPending = outcome.OwnersPending, outcome.Blocker });
    }

    // Absent, removed meanwhile, or another account's own: one answer for all three.
    private static IResult ProviderGone() => Results.NotFound(new
    {
        error = "This provider no longer exists: it was removed elsewhere, or it is not yours. Reload Settings to see the current providers."
    });

    private static IResult AdministratorRequired() =>
        Results.Json(new { error = "This requires an Administrator.", code = "administrator_required" }, statusCode: StatusCodes.Status403Forbidden);

    private sealed record ProviderRowScope(Guid? Owner);

    // Another owner's private provider reads as absent, for an Administrator too.
    private static async Task<ProviderRowScope?> ReadScopeAsync(string connectionString, Guid caller, Guid providerId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, caller, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT owner_user_id FROM providers WHERE id=@id AND (owner_user_id IS NULL OR owner_user_id=@owner)", ownerDb.Connection);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("owner", caller);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new(reader.IsDBNull(0) ? null : reader.GetGuid(0)) : null;
    }

    private static async Task<IResult> DeletePersonalAsync(
        Guid providerId, string connectionString, Guid owner, ProviderPluginDescriptorCatalog plugins, AssistantDeltaBroadcaster broadcaster,
        CancellationToken cancellationToken, long? expectedConversationCount, Guid? expectedReplacementProviderId, string? expectedReplacementModel)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        try
        {
            await LockOwnerAsync(connection, transaction, owner, cancellationToken);
            var conversations = await LockDependentsAsync(connection, transaction, owner, providerId, int.MaxValue, cancellationToken);
            var preview = await ReadPersonalPreviewAsync(connection, transaction, owner, providerId, plugins, cancellationToken);
            if (preview is null) return ProviderGone();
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
                await MigrateAsync(connection, transaction, owner, conversations, preview.ReplacementProviderId!.Value, preview.ReplacementModel!, cancellationToken);
            await UnpinProjectsAsync(connection, transaction, owner, providerId, cancellationToken);

            // Historical snapshot identifiers are provenance, not live selections.
            // Delete only registry configuration; never alter historical snapshots.
            await using (var delete = Command("""
                WITH deleted AS (
                    DELETE FROM providers WHERE id=@id AND owner_user_id=@owner
                    RETURNING display_order)
                UPDATE providers SET display_order=display_order-1
                WHERE owner_user_id=@owner AND display_order > (SELECT display_order FROM deleted);
                """, connection, transaction, owner, providerId))
                await delete.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            foreach (var conversationId in conversations)
                broadcaster.NotifyDurableStateChanged(owner, conversationId);
            return Results.NoContent();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return Results.Conflict(new { error = BusyMessage });
        }
    }

    // FOR UPDATE, unlike the owner's other writers (FOR NO KEY UPDATE): ActiveWorkSql must also see work registered under
    // the owner's key share alone (goal and skill-learning calls, claims, foreign-key inserts), so it waits for those to commit.
    internal static async Task LockOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM users WHERE id=@owner FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    // Other writers can lock a job or binding before the owner. Never wait on those rows while holding the owner lock.
    internal static async Task<List<Guid>> LockDependentsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid providerId, int limit, CancellationToken cancellationToken)
    {
        const string lockSql = """
            WITH batch AS (
                SELECT id FROM conversations
                WHERE owner_user_id=@owner AND provider_id=@id
                ORDER BY id LIMIT @limit)
            SELECT j.id FROM cron_jobs j
            WHERE j.owner_user_id=@owner AND j.conversation_id IN (SELECT id FROM batch)
            ORDER BY j.id FOR UPDATE OF j NOWAIT;
            WITH batch AS (
                SELECT id FROM conversations
                WHERE owner_user_id=@owner AND provider_id=@id
                ORDER BY id LIMIT @limit)
            SELECT b.id FROM channel_bindings b
            WHERE b.owner_user_id=@owner AND b.conversation_id IN (SELECT id FROM batch)
            ORDER BY b.id FOR UPDATE OF b NOWAIT;
            SELECT id FROM conversations
            WHERE owner_user_id=@owner AND provider_id=@id
            ORDER BY id LIMIT @limit FOR UPDATE NOWAIT;
            SELECT id FROM projects
            WHERE owner_user_id=@owner AND default_provider_id=@id
            ORDER BY id FOR UPDATE NOWAIT;
            """;
        var conversations = new List<Guid>();
        await using var locked = Command(lockSql, connection, transaction, owner, providerId);
        locked.Parameters.AddWithValue("limit", limit);
        await using var reader = await locked.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) { }
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) { }
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) conversations.Add(reader.GetGuid(0));
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) { }
        return conversations;
    }

    internal static async Task MigrateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, IReadOnlyList<Guid> conversations,
        Guid replacement, string model, CancellationToken cancellationToken)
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
        await using var migrate = new NpgsqlCommand(migrateSql, connection, transaction);
        migrate.Parameters.AddWithValue("owner", owner);
        migrate.Parameters.AddWithValue("conversations", conversations.ToArray());
        migrate.Parameters.AddWithValue("replacement", replacement);
        migrate.Parameters.AddWithValue("model", model);
        await migrate.ExecuteNonQueryAsync(cancellationToken);
    }

    // A project's default model belongs to its default provider (projects CHECK),
    // so the provider's ON DELETE SET NULL alone would violate it: clear both.
    internal static async Task UnpinProjectsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid providerId, CancellationToken cancellationToken)
    {
        await using var unpin = Command("""
            UPDATE projects SET default_provider_id=NULL, default_model=NULL,
                revision=revision+1, updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND default_provider_id=@id;
            """, connection, transaction, owner, providerId);
        await unpin.ExecuteNonQueryAsync(cancellationToken);
    }

    // Everything that makes a removal wait: this owner's queued, running or unsettled work on the provider.
    internal const string ActiveWorkSql = """
        EXISTS (SELECT 1 FROM runs r WHERE r.owner_user_id=@owner
            AND r.status IN ('queued','running') AND (r.provider_id=@id OR EXISTS (
                SELECT 1 FROM conversations c WHERE c.id=r.conversation_id AND c.provider_id=@id)))
        OR EXISTS (SELECT 1 FROM exec_jobs e WHERE e.owner_user_id=@owner
            AND (e.status IN ('queued','running')
                OR (e.started_at IS NOT NULL AND e.process_settled_at IS NULL)) AND (EXISTS (
                SELECT 1 FROM conversations c WHERE c.id=e.conversation_id AND c.provider_id=@id)
            OR EXISTS (SELECT 1 FROM runs r WHERE r.id=e.originating_run_id AND r.provider_id=@id)))
        OR EXISTS (SELECT 1 FROM conversation_compactions cc WHERE cc.owner_user_id=@owner
            AND cc.status='pending' AND (cc.provider_id=@id OR EXISTS (
                SELECT 1 FROM conversations c WHERE c.id=cc.conversation_id AND c.provider_id=@id)))
        -- A started side question older than SideQuestionService.StaleAfter is no longer in flight.
        OR EXISTS (SELECT 1 FROM side_question_calls side WHERE side.owner_user_id=@owner
            AND side.provider_id=@id AND side.status='started'
            AND side.created_at > clock_timestamp() - interval '5 minutes')
        OR EXISTS (SELECT 1 FROM skill_learning_calls call
            INNER JOIN skill_learning_jobs job ON job.id=call.job_id
            INNER JOIN execution_scopes scope ON scope.id=job.scope_id
            WHERE scope.owner_user_id=@owner AND call.provider_id=@id AND call.status='started')
        OR EXISTS (SELECT 1 FROM conversation_goal_ledger_updates gl WHERE gl.owner_user_id=@owner
            AND gl.status='pending' AND (gl.provider_id=@id OR EXISTS (
                SELECT 1 FROM conversations c WHERE c.id=gl.conversation_id AND c.provider_id=@id)
                OR EXISTS(SELECT 1 FROM jsonb_array_elements(gl.summary_requests) summary
                    WHERE summary->>'state'='running' AND summary->>'providerId'=@id::text)))
        """;

    private static async Task<ProviderDeletionPreview?> ReadPersonalPreviewAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid ownerId,
        Guid providerId, ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT p.name,
                (SELECT count(*) FROM conversations c WHERE c.owner_user_id=@owner AND c.provider_id=p.id),
                CASE WHEN d.default_chat_provider_id=p.id THEN ARRAY['Chat'] ELSE ARRAY[]::text[] END,
                replacement.id, replacement.name, replacement.model, replacement.enabled, replacement.type,
                {ActiveWorkSql}, replacement.configuration->>'useFor'
            FROM providers p
            LEFT JOIN provider_defaults d ON d.owner_user_id=p.owner_user_id
            LEFT JOIN providers replacement ON replacement.id=harness_effective_chat_provider(@owner)
                AND (replacement.owner_user_id IS NULL OR replacement.owner_user_id=@owner)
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
            && plugin.Supports(ProviderPurpose.Chat, ProviderUsage.FromStored(reader.IsDBNull(9) ? null : reader.GetString(9)));
        // The only role a personal provider can hold is its owner's Chat preference, which Account → Providers changes.
        var blocker = roles.Length > 0
            ? "This provider is your default for new chats. Choose another default under Account → Providers, then remove it."
            : active ? "This provider or its conversations have queued or running work. Finish or cancel that work before removal."
            : count > 0 && !eligible ? "Choose an enabled default chat provider before removing this provider's conversation selections."
            : null;
        return new(providerId, reader.GetString(0), count, roles, active,
            replacementId, reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), blocker);
    }

    /// <summary>
    /// The safe aggregate an Administrator sees: counts across owners, one bounded read per owner, no private name or
    /// identifier. Null when the shared provider does not exist (any more).
    /// </summary>
    internal static async Task<ProviderDeletionPreview?> ReadSharedPreviewAsync(
        string connectionString, Guid providerId, ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        string name;
        string[] roles;
        Guid? replacementId;
        string? replacementName;
        string? replacementModel;
        var eligible = false;
        var retiring = false;
        long ownersPending = 0;
        await using (var connection = await SystemDb.OpenAsync(connectionString, cancellationToken))
        {
            await using var command = new NpgsqlCommand("""
                SELECT p.name,
                    array_remove(ARRAY[
                        CASE WHEN d.default_chat_provider_id=p.id THEN 'Chat' END,
                        CASE WHEN d.default_goal_ledger_provider_id=p.id THEN 'Goal ledger' END,
                        CASE WHEN d.default_skill_learning_provider_id=p.id THEN 'Skill learning' END,
                        CASE WHEN d.default_compaction_provider_id=p.id THEN 'Compaction' END,
                        CASE WHEN d.default_memory_curator_provider_id=p.id THEN 'Memory curator' END,
                        CASE WHEN d.default_embedding_provider_id=p.id THEN 'Embeddings' END,
                        CASE WHEN d.default_speech_to_text_provider_id=p.id THEN 'Speech to text' END,
                        CASE WHEN d.default_text_to_speech_provider_id=p.id THEN 'Text to speech' END,
                        CASE WHEN d.default_image_generation_provider_id=p.id THEN 'Image generation' END,
                        CASE WHEN d.default_music_generation_provider_id=p.id THEN 'Music generation' END,
                        CASE WHEN d.default_sound_effect_generation_provider_id=p.id THEN 'Sound-effect generation' END,
                        CASE WHEN d.default_reranking_provider_id=p.id THEN 'Reranking' END,
                        CASE WHEN d.default_feedback_curation_provider_id=p.id THEN 'Feedback curation' END], NULL),
                    replacement.id, replacement.name, replacement.model, replacement.enabled, replacement.type, replacement.retiring_at IS NULL,
                    p.retiring_at IS NOT NULL, COALESCE(retirement.owners_pending, 0), replacement.configuration->>'useFor'
                FROM providers p
                LEFT JOIN provider_defaults d ON d.owner_user_id IS NULL
                LEFT JOIN provider_retirements retirement ON retirement.provider_id=p.id
                LEFT JOIN providers replacement ON replacement.id=d.default_chat_provider_id AND replacement.owner_user_id IS NULL
                WHERE p.id=@id AND p.owner_user_id IS NULL;
                """, connection);
            command.Parameters.AddWithValue("id", providerId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            name = reader.GetString(0);
            roles = reader.GetFieldValue<string[]>(1);
            replacementId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
            replacementName = reader.IsDBNull(3) ? null : reader.GetString(3);
            replacementModel = reader.IsDBNull(4) ? null : reader.GetString(4);
            eligible = replacementId is not null && replacementId != providerId && reader.GetBoolean(5) && reader.GetBoolean(7)
                && plugins.TryGet(reader.GetString(6), out var plugin)
                && plugin.Supports(ProviderPurpose.Chat, ProviderUsage.FromStored(reader.IsDBNull(10) ? null : reader.GetString(10)));
            retiring = reader.GetBoolean(8);
            ownersPending = reader.GetInt32(9);
        }
        long conversations = 0, projects = 0, preferences = 0, affected = 0;
        var active = false;
        // Disabled and deleting accounts count: their selections are part of this removal too (spec 8.3).
        foreach (var owner in await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
            await using var command = Command($"""
                SELECT (SELECT count(*) FROM conversations c WHERE c.owner_user_id=@owner AND c.provider_id=@id),
                       (SELECT count(*) FROM projects p WHERE p.owner_user_id=@owner AND p.default_provider_id=@id),
                       (SELECT count(*) FROM provider_defaults d WHERE d.owner_user_id=@owner AND d.default_chat_provider_id=@id),
                       {ActiveWorkSql}
                """, ownerDb.Connection, null, owner, providerId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var (ownerConversations, ownerProjects, ownerPreferences) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
            conversations += ownerConversations;
            projects += ownerProjects;
            preferences += ownerPreferences;
            active |= reader.GetBoolean(3);
            if (ownerConversations + ownerProjects + ownerPreferences > 0 || reader.GetBoolean(3)) affected++;
        }
        var blocker = roles.Length > 0
            ? $"Choose a different default provider for these roles before removal: {string.Join(", ", roles)}."
            : conversations > 0 && !eligible ? "Choose an enabled default chat provider before removing this provider's conversation selections."
            : active ? "Some accounts have queued or running work on this provider. Removal stops new work now and finishes when that work settles."
            : null;
        return new(providerId, name, conversations, roles, active, eligible ? replacementId : null, eligible ? replacementName : null,
            eligible ? replacementModel : null, blocker, ProviderScope.Instance, affected, projects, preferences, retiring, ownersPending);
    }

    private enum SharedFence { Fenced, DefaultRolesChanged, ProviderGone }

    // The fence: disabled, marked retiring and recorded, atomically, under the lock every shared-provider edit takes.
    // A retiring provider cannot gain a reference (the union triggers) and queued work on a disabled one does not dispatch.
    private static async Task<SharedFence> FenceSharedAsync(string connectionString, Guid providerId, Guid requester, ProviderDeletionPreview preview, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var instance = new NpgsqlCommand("SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", connection, transaction))
            await instance.ExecuteScalarAsync(cancellationToken);
        await using (var defaults = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM provider_defaults d WHERE d.owner_user_id IS NULL AND @id IN (
                d.default_chat_provider_id, d.default_goal_ledger_provider_id, d.default_skill_learning_provider_id,
                d.default_compaction_provider_id, d.default_memory_curator_provider_id, d.default_embedding_provider_id,
                d.default_speech_to_text_provider_id, d.default_text_to_speech_provider_id, d.default_image_generation_provider_id,
                d.default_music_generation_provider_id, d.default_sound_effect_generation_provider_id,
                d.default_reranking_provider_id, d.default_feedback_curation_provider_id))
            """, connection, transaction))
        {
            defaults.Parameters.AddWithValue("id", providerId);
            if (await defaults.ExecuteScalarAsync(cancellationToken) is true) return SharedFence.DefaultRolesChanged;
        }
        await using (var fence = new NpgsqlCommand("""
            WITH fenced AS (
                UPDATE providers SET enabled=FALSE, retiring_at=COALESCE(retiring_at, clock_timestamp())
                WHERE id=@id AND owner_user_id IS NULL
                RETURNING id)
            INSERT INTO provider_retirements (provider_id, replacement_provider_id, replacement_model, requested_by_user_id)
            SELECT id, @replacement, @model, @requester FROM fenced
            ON CONFLICT (provider_id) DO UPDATE SET replacement_provider_id=EXCLUDED.replacement_provider_id,
                replacement_model=EXCLUDED.replacement_model, requested_by_user_id=EXCLUDED.requested_by_user_id, blocker=NULL;
            """, connection, transaction))
        {
            fence.Parameters.AddWithValue("id", providerId);
            fence.Parameters.Add(new NpgsqlParameter("replacement", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)preview.ReplacementProviderId ?? DBNull.Value });
            fence.Parameters.Add(new NpgsqlParameter("model", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)preview.ReplacementModel ?? DBNull.Value });
            fence.Parameters.AddWithValue("requester", requester);
            // No row: a concurrent removal deleted the provider (under this same instance lock), so there is nothing to
            // fence and the retirement's foreign key must not be reached.
            if (await fence.ExecuteNonQueryAsync(cancellationToken) == 0) return SharedFence.ProviderGone;
        }
        await transaction.CommitAsync(cancellationToken);
        return SharedFence.Fenced;
    }

    internal static NpgsqlCommand Command(string sql, NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid ownerId, Guid providerId)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("id", providerId);
        return command;
    }
}

internal sealed record ProviderRetirementOutcome(bool Completed, int OwnersPending, string? Blocker);

/// <summary>
/// Finishes a fenced shared-provider removal, one owner's bounded transaction at a time. It serializes with account purge
/// on the owner row, skips an owner whose work has not settled, migrates selections only to the approved shared
/// replacement, and starts no work: it never reactivates an account or replays anything.
/// </summary>
internal sealed class ProviderRetirementProcessor(
    IConfiguration configuration, AssistantDeltaBroadcaster broadcaster, ILogger<ProviderRetirementProcessor> logger)
{
    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<IReadOnlyList<Guid>> PendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT provider_id FROM provider_retirements ORDER BY requested_at, provider_id", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var pending = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) pending.Add(reader.GetGuid(0));
        return pending;
    }

    /// <summary>One pass over every owner. Progress is durable per owner, so an interrupted pass only repeats what remains.</summary>
    internal async Task<ProviderRetirementOutcome> ProcessAsync(Guid providerId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var retirement = await ReadAsync(providerId, cancellationToken);
            if (retirement is null) return new(true, 0, null);
            var pending = 0;
            string? blocker = null;
            foreach (var owner in await AccountDirectory.AllOwnersAsync(_connectionString, cancellationToken))
            {
                try
                {
                    while (true)
                    {
                        var step = await ProcessOwnerAsync(owner, providerId, retirement, cancellationToken);
                        if (step == OwnerStep.Busy) pending++;
                        if (step == OwnerStep.NoReplacement)
                        {
                            pending++;
                            blocker = "Choose an enabled default chat provider so the remaining conversation selections can move to it, then remove this provider again.";
                        }
                        if (step != OwnerStep.More) break;
                    }
                }
                catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
                {
                    pending++;
                }
            }
            if (pending == 0 && await TryFinishAsync(providerId, cancellationToken)) return new(true, 0, null);
            await RecordAsync(providerId, pending, blocker, cancellationToken);
            return new(false, pending, blocker);
        }
        finally { _gate.Release(); }
    }

    private enum OwnerStep { Done, More, Busy, NoReplacement }
    private sealed record Retirement(Guid? Replacement, string? Model);

    private async Task<Retirement?> ReadAsync(Guid providerId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        // The replacement approved at the fence counts only while it can still take conversations: enabled, not itself
        // being removed, and with a Use for that serves them. Otherwise the selections wait for a new approval.
        await using var command = new NpgsqlCommand($"""
            SELECT r.replacement_provider_id, r.replacement_model
            FROM provider_retirements r
            JOIN providers replacement ON replacement.id=r.replacement_provider_id
            WHERE r.provider_id=@id AND replacement.owner_user_id IS NULL AND replacement.enabled AND replacement.retiring_at IS NULL
              AND {ProviderUsage.ServesConversationsSql("replacement")}
            UNION ALL
            SELECT NULL, NULL FROM provider_retirements r WHERE r.provider_id=@id
            LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("id", providerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1))
            : null;
    }

    private async Task<OwnerStep> ProcessOwnerAsync(Guid owner, Guid providerId, Retirement retirement, CancellationToken cancellationToken)
    {
        List<Guid> conversations;
        bool more;
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken))
        {
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            // The purge path holds this row, so a purged account simply has nothing left here.
            await ProviderDeletion.LockOwnerAsync(connection, transaction, owner, cancellationToken);
            await using (var active = ProviderDeletion.Command($"SELECT {ProviderDeletion.ActiveWorkSql}", connection, transaction, owner, providerId))
                if (await active.ExecuteScalarAsync(cancellationToken) is true) return OwnerStep.Busy;
            conversations = await ProviderDeletion.LockDependentsAsync(connection, transaction, owner, providerId, ProviderDeletion.ConversationsPerOwnerTransaction + 1, cancellationToken);
            more = conversations.Count > ProviderDeletion.ConversationsPerOwnerTransaction;
            if (more) conversations.RemoveAt(conversations.Count - 1);
            if (conversations.Count > 0)
            {
                if (retirement.Replacement is not { } replacement) return OwnerStep.NoReplacement;
                await ProviderDeletion.MigrateAsync(connection, transaction, owner, conversations, replacement, retirement.Model!, cancellationToken);
            }
            await ProviderDeletion.UnpinProjectsAsync(connection, transaction, owner, providerId, cancellationToken);
            // Its next Chat falls back to the instance default, which is never this provider.
            await using (var preference = ProviderDeletion.Command(
                "DELETE FROM provider_defaults WHERE owner_user_id=@owner AND default_chat_provider_id=@id", connection, transaction, owner, providerId))
                await preference.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        foreach (var conversationId in conversations)
            broadcaster.NotifyDurableStateChanged(owner, conversationId);
        return more ? OwnerStep.More : OwnerStep.Done;
    }

    private async Task<bool> TryFinishAsync(Guid providerId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var instance = new NpgsqlCommand("SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", connection, transaction))
            await instance.ExecuteScalarAsync(cancellationToken);
        await using var delete = new NpgsqlCommand("""
            WITH deleted AS (
                DELETE FROM providers WHERE id=@id AND owner_user_id IS NULL AND retiring_at IS NOT NULL
                RETURNING display_order)
            UPDATE providers SET display_order=display_order-1
            WHERE owner_user_id IS NULL AND display_order > (SELECT display_order FROM deleted);
            """, connection, transaction);
        delete.Parameters.AddWithValue("id", providerId);
        try
        {
            await delete.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The foreign key is the proof: some reference remains that the pass did not see. The next pass takes it.
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Provider {ProviderId} still has references; its removal continues on the next pass.", providerId);
            return false;
        }
    }

    private async Task RecordAsync(Guid providerId, int pending, string? blocker, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("UPDATE provider_retirements SET owners_pending=@pending, blocker=@blocker WHERE provider_id=@id", connection);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("pending", pending);
        command.Parameters.Add(new NpgsqlParameter("blocker", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)blocker ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// The durable half of a global provider change: finishes fenced removals and retries affected goal ledgers, one owner's
/// transaction at a time and resumable from the request's cursor (spec 8.3, 9.4). An idle pass costs one read per table.
/// </summary>
internal sealed class ProviderMaintenanceWorker(
    IConfiguration configuration, ProviderRetirementProcessor retirements, DatabaseInitializationReadiness readiness,
    ILogger<ProviderMaintenanceWorker> logger, GoalLedgerWakeSignal? goalWake = null) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    internal const int OwnersPerPass = 25;
    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try { await RunPassAsync(stoppingToken); }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Provider maintenance failed; it will be retried.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RunPassAsync(CancellationToken cancellationToken)
    {
        foreach (var provider in await retirements.PendingAsync(cancellationToken))
            await retirements.ProcessAsync(provider, cancellationToken);
        await RetryGoalsAsync(cancellationToken);
    }

    /// <summary>Takes up to <see cref="OwnersPerPass"/> active owners from each request; only their work starts anything.</summary>
    internal async Task RetryGoalsAsync(CancellationToken cancellationToken)
    {
        var requests = new List<(Guid Id, Guid? Provider, Guid? Cursor, DateTime Requested)>();
        await using (var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken))
        {
            await using var command = new NpgsqlCommand("SELECT id, provider_id, owner_cursor, requested_at FROM provider_maintenance_requests ORDER BY requested_at, id", connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                requests.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.GetDateTime(3)));
        }
        if (requests.Count == 0) return;
        var owners = await AccountDirectory.ActiveOwnersAsync(_connectionString, cancellationToken);
        foreach (var (id, provider, cursor, requested) in requests)
        {
            var page = owners.Where(owner => cursor is null || owner.CompareTo(cursor.Value) > 0).Take(OwnersPerPass).ToArray();
            foreach (var owner in page)
            {
                bool retried;
                await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken))
                {
                    await using var retry = new NpgsqlCommand("SELECT harness_retry_goal_configuration_for_owner(@owner, @provider)", ownerDb.Connection);
                    retry.Parameters.AddWithValue("owner", owner);
                    retry.Parameters.Add(new NpgsqlParameter("provider", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)provider ?? DBNull.Value });
                    retried = await retry.ExecuteScalarAsync(cancellationToken) is > 0;
                }
                // After the scope's commit: re-armed evidence is new goal work.
                if (retried) goalWake?.Signal();
            }
            await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
            // A newer change renews the request (its time, from the first owner again), which must then survive this page.
            await using var settle = new NpgsqlCommand(page.Length < OwnersPerPass
                ? "DELETE FROM provider_maintenance_requests WHERE id=@id AND requested_at=@requested"
                : "UPDATE provider_maintenance_requests SET owner_cursor=@next WHERE id=@id AND requested_at=@requested", connection);
            settle.Parameters.AddWithValue("id", id);
            settle.Parameters.AddWithValue("requested", requested);
            if (page.Length >= OwnersPerPass) settle.Parameters.AddWithValue("next", page[^1]);
            await settle.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
