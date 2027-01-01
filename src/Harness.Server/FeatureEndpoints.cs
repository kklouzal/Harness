using Microsoft.AspNetCore.Http.HttpResults;
using Npgsql;
using NpgsqlTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class FeatureEndpoints
{
    private const int MaxAgentNameLength = 100;
    internal const int MaxSystemPromptBytes = 48 * 1024;
    private const int MaxConversationTitleLength = 200;
    internal const int MaxMessageLength = 20_000;
    private const int MaxTurnRequestIdLength = 200;

    internal static void MapHarnessFeatures(this WebApplication app)
    {
        app.MapGet("/api/agents", ListAgentsAsync);
        app.MapMemoryIndex();
        app.MapAgentInstructionFiles();
        app.MapPost("/api/agents", CreateAgentAsync);
        app.MapPut("/api/agents/{agentId:guid}", UpdateAgentAsync);
        app.MapDelete("/api/agents/{agentId:guid}", DeleteAgentAsync);
        app.MapConversationList();
        app.MapListOrder();
        app.MapPost("/api/agents/{agentId:guid}/conversations", CreateConversationAsync);
        app.MapPut("/api/conversations/{conversationId:guid}", UpdateConversationAsync);
        app.MapGet("/api/conversations/search", SearchConversationsAsync);
        app.MapConversationMessageSearch();
        app.MapConversationRelatedMessages();
        app.MapDelete("/api/conversations/{conversationId:guid}", DeleteConversationAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/messages", ListMessagesAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/reasoning-messages", ListReasoningMessagesAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/reasoning-messages/content", ListReasoningContentAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/compactions", ListCompactionsAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/compactions/{compactionId:guid}", GetCompactionAsync);
        app.MapConversationMaintenanceFailures();
        app.MapPost("/api/conversations/{conversationId:guid}/compactions", CompactOrdinaryConversationAsync);
        // Keyed by the caller's own id: another account's conversation reads as "nothing running, no outcome".
        app.MapGet("/api/conversations/{conversationId:guid}/compactions/manual",
            (Guid conversationId, CurrentIdentity currentIdentity, ManualConversationCompactionService manualCompaction) =>
                Results.Ok(manualCompaction.State(currentIdentity.User.Id, conversationId)));
        app.MapPost("/api/conversations/{conversationId:guid}/context-reset", ResetConversationContextAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/messages", CreateMessageAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/context-estimate", EstimateContextAsync);
        app.MapExecutionScopeEndpoints();
        app.MapPost("/api/conversations/{conversationId:guid}/turns", CreateTurnAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/events", ConversationEvents.StreamAsync);
        app.MapGet(
            "/api/conversations/{conversationId:guid}/runs/{runId:guid}/interactive-sessions/{sessionId:guid}/events",
            InteractiveTerminalEvents.StreamAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/runs", ListRunsAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/history-window", HistoryWindowAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/history", HistoryAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/tool-executions", ListConversationToolExecutionsAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/tool-executions/output", ListToolOutputAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/subagents", ListLinkedSubagentsAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/team/messages", ListTeamMessagesAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/exec-jobs", ListExecJobsAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/exec-jobs/{jobId:guid}", GetExecJobAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/exec-jobs/{jobId:guid}/cancel", CancelExecJobAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/tool-executions/{executionId:guid}/background", GetBackgroundMove);
        app.MapPost("/api/conversations/{conversationId:guid}/tool-executions/{executionId:guid}/background", MoveToBackgroundAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/exec-jobs/{jobId:guid}/settle", SettleExecJobAsync);
        app.MapGet("/api/runs/{runId:guid}", GetRunAsync);
        app.MapPost("/api/runs/{runId:guid}/cancel", CancelRunAsync);
        app.MapPost("/api/runs/{runId:guid}/steer", SteerRunAsync);
        app.MapGet("/api/runs/{runId:guid}/tool-executions", ListToolExecutionsAsync);
        app.MapGet("/api/providers", ListProvidersAsync);
        app.MapGet("/api/admin/providers", ListSharedProvidersAsync).RequireAdministrator();
        app.MapPost("/api/providers", CreateProviderAsync);
        app.MapPut("/api/providers/{providerId:guid}", UpdateProviderAsync).AddEndpointFilter(ProbeChangedProviderAsync);
        app.MapPut("/api/providers/{providerId:guid}/pricing", UpdateProviderPricingAsync);
        app.MapGet("/api/providers/{providerId:guid}/deletion-preview", ProviderDeletion.PreviewAsync);
        app.MapDelete("/api/providers/{providerId:guid}", ProviderDeletion.DeleteAsync).AddEndpointFilter(ProbeChangedProviderAsync);
        app.MapPut("/api/providers/reorder", ReorderProvidersAsync);
        // A person's own Chat preference, from the visible union. The instance's default has its own route.
        app.MapPut("/api/providers/default-chat/{providerId:guid}", SetPersonalChatPreferenceAsync);
        app.MapDelete("/api/providers/default-chat", ClearPersonalChatPreferenceAsync);
        app.MapPut("/api/admin/providers/default-chat/{providerId:guid}", SetInstanceDefaultChatProviderAsync).RequireAdministrator();
        app.MapDelete("/api/admin/providers/default-chat", ClearInstanceDefaultChatProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-skill-learning/{providerId:guid}", SetDefaultSkillLearningProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-skill-learning", ClearDefaultSkillLearningProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-compaction/{providerId:guid}", SetDefaultCompactionProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-compaction", ClearDefaultCompactionProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-memory-curator/{providerId:guid}", SetDefaultMemoryCuratorProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-memory-curator", ClearDefaultMemoryCuratorProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-embedding/{providerId:guid}", SetDefaultEmbeddingProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-speech-to-text/{providerId:guid}", SetDefaultSpeechToTextProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-speech-to-text", ClearDefaultSpeechToTextProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-text-to-speech/{providerId:guid}", SetDefaultTextToSpeechProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-text-to-speech", ClearDefaultTextToSpeechProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-image-generation/{providerId:guid}", SetDefaultImageGenerationProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-image-generation", ClearDefaultImageGenerationProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-music-generation/{providerId:guid}", SetDefaultMusicGenerationProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-music-generation", ClearDefaultMusicGenerationProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-sound-effect-generation/{providerId:guid}", SetDefaultSoundEffectGenerationProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-sound-effect-generation", ClearDefaultSoundEffectGenerationProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-reranking/{providerId:guid}", SetDefaultRerankingProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-reranking", ClearDefaultRerankingProviderAsync).RequireAdministrator();
        app.MapPut("/api/providers/default-feedback-curation/{providerId:guid}", SetDefaultFeedbackCurationProviderAsync).RequireAdministrator();
        app.MapDelete("/api/providers/default-feedback-curation", ClearDefaultFeedbackCurationProviderAsync).RequireAdministrator();
        app.MapGet("/api/providers/{providerId:guid}/status", GetProviderStatusAsync);
        app.MapGet("/api/providers/{providerId:guid}/models", GetProviderModelsAsync);
        app.MapPost("/api/providers/model-catalog", DiscoverProviderModelsAsync);
        app.MapGet("/api/providers/{providerId:guid}/capabilities", GetProviderCapabilitiesAsync);
        app.MapPut("/api/conversations/{conversationId:guid}/provider/{providerId:guid}", SwitchConversationProviderAsync);
        app.MapPut("/api/conversations/{conversationId:guid}/provider-selection", SelectConversationProviderAsync);
        app.MapPut("/api/conversations/{conversationId:guid}/subagent-number", SubagentNumber.SaveAsync);
    }

    // The visible union, as every signed-in section consumes it (spec 8.2, 9.1): enabled shared services and the caller's
    // own native configurations. A shared service's endpoint and configuration stay behind the administrative route.
    private static async Task<IResult> ListProvidersAsync(IConfiguration configuration, ProviderPluginDescriptorCatalog providerPlugins, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order,
                   p.embedding_dimensions,
                   p.configuration::text,
                   COALESCE(p.id = harness_effective_chat_provider(@owner), FALSE),
                   COALESCE(p.id = d.effective_compaction_provider_id, FALSE),
                   COALESCE(p.id = d.effective_memory_curator_provider_id, FALSE),
                   COALESCE(p.id = d.default_embedding_provider_id, FALSE),
                   COALESCE(p.id = d.default_speech_to_text_provider_id, FALSE),
                   COALESCE(p.id = d.default_text_to_speech_provider_id, FALSE),
                   COALESCE(p.id = d.default_image_generation_provider_id, FALSE),
                   COALESCE(p.id = d.default_skill_learning_provider_id, FALSE),
                   EXISTS (SELECT 1 FROM provider_defaults own WHERE own.owner_user_id = @owner AND own.default_chat_provider_id = p.id)
            FROM providers p LEFT JOIN provider_defaults d ON d.owner_user_id IS NULL
            WHERE (p.owner_user_id = @owner OR (p.owner_user_id IS NULL AND p.enabled)) AND p.retiring_at IS NULL
            ORDER BY p.owner_user_id IS NOT NULL, p.display_order, p.id;
            """;
        var result = new List<VisibleProviderResponse>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var native = !reader.IsDBNull(1);
            providerPlugins.TryGet(reader.GetString(3), out var descriptor);
            result.Add(new(
                reader.GetGuid(0), native ? ProviderScope.Personal : ProviderScope.Instance, reader.GetString(2), reader.GetString(3),
                reader.GetString(5), reader.GetInt32(6), reader.GetBoolean(7), reader.GetInt32(8),
                reader.IsDBNull(9) ? null : reader.GetInt32(9),
                native ? ProviderUsage.ApiConfiguration(descriptor, reader.GetString(10)) : null,
                reader.GetBoolean(11), reader.GetBoolean(12), reader.GetBoolean(13), reader.GetBoolean(14), reader.GetBoolean(15),
                reader.GetBoolean(16), reader.GetBoolean(17), reader.GetBoolean(18), reader.GetBoolean(19),
                ProviderUsage.ApiValue(descriptor, reader.GetString(10))));
        }
        return Results.Ok(result);
    }

    // Full detail of the shared catalog, with the instance's defaults, for Settings.
    private static async Task<IResult> ListSharedProvidersAsync(IConfiguration configuration, ProviderPluginDescriptorCatalog providerPlugins, ProviderCredentialStore credentials, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order,
                   p.embedding_dimensions,
                   p.configuration::text,
                   COALESCE(p.id = d.default_chat_provider_id, FALSE),
                   COALESCE(p.id = d.default_compaction_provider_id, FALSE),
                   COALESCE(p.id = d.default_memory_curator_provider_id, FALSE),
                   COALESCE(p.id = d.default_embedding_provider_id, FALSE),
                   COALESCE(p.id = d.default_speech_to_text_provider_id, FALSE),
                   COALESCE(p.id = d.default_text_to_speech_provider_id, FALSE),
                   COALESCE(p.id = d.default_image_generation_provider_id, FALSE),
                   COALESCE(p.id = d.default_skill_learning_provider_id, FALSE),
                   p.retiring_at IS NOT NULL, p.credential_kind, p.credential_ciphertext,
                   COALESCE(p.id = d.default_music_generation_provider_id, FALSE),
                   COALESCE(p.id = d.default_sound_effect_generation_provider_id, FALSE),
                   COALESCE(p.id = d.default_reranking_provider_id, FALSE),
                   COALESCE(p.id = d.default_feedback_curation_provider_id, FALSE),
                   p.embedding_space_changed_at, p.embedding_previous_dimensions
            FROM providers p LEFT JOIN provider_defaults d ON d.owner_user_id IS NULL
            WHERE p.owner_user_id IS NULL ORDER BY p.display_order, p.id;
            """;
        var result = new List<ProviderResponse>();
        await using var connection = await SystemDb.OpenAsync(ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres"), cancellationToken);
        await using (var command = new NpgsqlCommand(sql, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) result.Add(ReadProviderResponse(reader, providerPlugins, credentials));
        await using var unavailable = new NpgsqlCommand("SELECT unavailable_default_roles FROM provider_defaults WHERE owner_user_id IS NULL", connection);
        return Results.Ok(new SharedProvidersResponse(result, await unavailable.ExecuteScalarAsync(cancellationToken) as string[] ?? []));
    }

    private static IResult AdministratorRequired() =>
        Results.Json(new { error = "This requires an Administrator.", code = "administrator_required" }, statusCode: StatusCodes.Status403Forbidden);

    private static bool IsAdministrator(CurrentIdentity identity) => identity.User.Role == AccountRoles.Administrator;

    /// <summary>
    /// The one write path for a provider record's scope. A shared record is written with no owner context and serializes on
    /// the instance row; a native one in its owner's transaction, serializing on the owner row as its other private work does.
    /// </summary>
    private sealed class ProviderWriteScope : IAsyncDisposable
    {
        private readonly IAsyncDisposable _resource;
        private ProviderWriteScope(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid? owner, IAsyncDisposable resource)
        {
            Connection = connection; Transaction = transaction; Owner = owner; _resource = resource;
        }

        internal NpgsqlConnection Connection { get; }
        internal NpgsqlTransaction Transaction { get; }
        internal Guid? Owner { get; }

        internal static async Task<ProviderWriteScope> OpenAsync(string connectionString, Guid? owner, CancellationToken cancellationToken)
        {
            if (owner is { } ownerId)
            {
                var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerId, cancellationToken);
                try
                {
                    await LockProviderRegistryAsync(ownerDb.Connection, ownerDb.Transaction, ownerId, cancellationToken);
                    return new(ownerDb.Connection, ownerDb.Transaction, owner, ownerDb);
                }
                catch
                {
                    await ownerDb.DisposeAsync();
                    throw;
                }
            }
            var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using (var instance = new NpgsqlCommand("SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", connection, transaction))
                    await instance.ExecuteScalarAsync(cancellationToken);
                return new(connection, transaction, null, connection);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        internal Task CommitAsync(CancellationToken cancellationToken) => Transaction.CommitAsync(cancellationToken);

        internal NpgsqlParameter OwnerParameter() => new("owner", NpgsqlDbType.Uuid) { Value = (object?)Owner ?? DBNull.Value };

        public async ValueTask DisposeAsync() => await _resource.DisposeAsync();
    }

    /// <summary>
    /// Which registry the caller may manage for this record: its own native one, or the shared one when Administrator.
    /// Another owner's private record answers exactly as an absent one, for an Administrator too (spec 7.2).
    /// </summary>
    private static async Task<(IResult? Refusal, Guid? Owner)> AuthorizeProviderManagementAsync(
        Guid providerId, string connectionString, CurrentIdentity identity, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT owner_user_id FROM providers WHERE id=@id AND (owner_user_id IS NULL OR owner_user_id=@owner)", ownerDb.Connection);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (ApiErrors.ProviderNotFound(), null);
        if (!reader.IsDBNull(0)) return (null, reader.GetGuid(0));
        return (IsAdministrator(identity) ? null : AdministratorRequired(), null);
    }

    private static async Task<IResult> CreateProviderAsync(ProviderMutationRequest request, IConfiguration configuration, ProviderPluginDescriptorCatalog providerPlugins, ProviderCredentialStore credentials, IProviderRegistryReader registry, ProviderPurposeCheck purposes, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        if (!providerPlugins.TryGet(request.Type, out var descriptor))
            return Invalid("Provider type is not installed.");
        if (!TryNormalizeProviderRequest(request, descriptor, out var input, out var error))
            return Invalid(error!);
        // The kind fixes the scope; nothing in the request can choose it.
        Guid? owner = ProviderScope.IsNative(descriptor.Type) ? currentIdentity.User.Id : null;
        if (owner is null && !IsAdministrator(currentIdentity)) return AdministratorRequired();
        var id = Guid.NewGuid();
        ProviderCredentialChange? credential;
        try
        {
            credential = credentials.Prepare(id, request.Credential, TakesCredential(descriptor), ProviderCredentialKinds.None, null,
                input!.BaseUrl is null ? null : new Uri(input.BaseUrl));
        }
        catch (ProviderCredentialRequestException refused) { return refused.ToResult(); }
        const string sql = """
            UPDATE providers
            SET display_order = display_order + 1
            WHERE owner_user_id IS NOT DISTINCT FROM @owner AND display_order >= @display_order;

            INSERT INTO providers (id, owner_user_id, created_by_user_id, name, type, base_url, model,
                request_timeout_seconds, enabled, display_order, embedding_dimensions, configuration)
            VALUES (@id, @owner, @creator, @name, @type, @base_url, @model, @timeout,
                @enabled, @display_order, @embedding_dimensions, @configuration::jsonb);
            """;
        await using var scope = await ProviderWriteScope.OpenAsync(configuration.GetConnectionString("Postgres")!, owner, cancellationToken);
        input = input! with
        {
            DisplayOrder = await NormalizeProviderOrderAsync(scope, input.DisplayOrder, false, cancellationToken)
        };
        await using var command = ProviderCommand(sql, scope, id, input);
        command.Parameters.AddWithValue("creator", currentIdentity.User.Id);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (credential is not null) await ProviderCredentialStore.WriteAsync(scope.Connection, scope.Transaction, id, credential, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        credentials.Invalidate(id);
        var dimensions = await FindDimensionsAfterSaveAsync(registry, purposes, currentIdentity.User.Id, id, cancellationToken);
        return Results.Created($"/api/providers/{id}", new ProviderResponse(id, owner, input.Name, input.Type,
            input.BaseUrl, input.Model, input.RequestTimeoutSeconds, input.Enabled, input.DisplayOrder,
            dimensions, ProviderConfiguration.Parse(input.ConfigurationJson),
            false, false, false, false, false, false, false, false, false,
            credential?.Ciphertext is { } stored ? credentials.Summarize(id, credential.Kind, stored) : ProviderCredentialSummary.None,
            ProviderUsage.ApiValue(descriptor, input.ConfigurationJson)));
    }

    // The saved provider's embedding dimensions, asked of its server (docs/providers.md#embedding-dimensions).
    private static async Task<int?> FindDimensionsAfterSaveAsync(IProviderRegistryReader registry, ProviderPurposeCheck purposes, Guid caller, Guid providerId,
        CancellationToken cancellationToken)
    {
        return await registry.GetAsync(caller, providerId, cancellationToken) is { } saved
            ? await purposes.FindDimensionsAfterSaveAsync(saved, cancellationToken) : null;
    }

    // An edited, disabled or removed provider that is down is probed at once (docs/providers.md#provider-outages): its
    // paused runs resume on the new settings or end, instead of waiting for the next scheduled attempt.
    private static async ValueTask<object?> ProbeChangedProviderAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        if (context.HttpContext.Request.RouteValues["providerId"] is string id && Guid.TryParse(id, out var providerId))
            context.HttpContext.RequestServices.GetRequiredService<ProviderOutageTracker>().ProviderChanged(providerId);
        return result;
    }

    private static async Task<IResult> UpdateProviderAsync(Guid providerId, ProviderMutationRequest request, IConfiguration configuration, ProviderPluginDescriptorCatalog providerPlugins, ProviderCredentialStore credentials, IProviderRegistryReader registry, ProviderPurposeCheck purposes, MemoryStore memoryStore, CurrentIdentity currentIdentity, MemoryMaintenanceCoordinator memoryMaintenance, MemoryWikiWakeSignal memoryWakeSignal, CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("Postgres")!;
        var (refusal, owner) = await AuthorizeProviderManagementAsync(providerId, connectionString, currentIdentity, cancellationToken);
        if (refusal is not null) return refusal;
        if (!providerPlugins.TryGet(request.Type, out var requestedDescriptor))
            return Invalid("Provider type is not installed.");
        if (!TryNormalizeProviderRequest(
                request, requestedDescriptor, out var input, out var error))
            return Invalid(error!);
        await using var scope = await ProviderWriteScope.OpenAsync(connectionString, owner, cancellationToken);
        var connection = scope.Connection;
        var transaction = scope.Transaction;
        const string stateSql = """
            SELECT p.display_order, p.type,
                   COALESCE(p.id = d.default_chat_provider_id, FALSE),
                   COALESCE(p.id = d.default_compaction_provider_id, FALSE),
                   COALESCE(p.id = d.default_memory_curator_provider_id, FALSE),
                   COALESCE(p.id = d.default_embedding_provider_id, FALSE),
                   COALESCE(p.id = d.default_speech_to_text_provider_id, FALSE),
                   COALESCE(p.id = d.default_text_to_speech_provider_id, FALSE),
                   COALESCE(p.id = d.default_image_generation_provider_id, FALSE),
                   COALESCE(p.id = d.default_skill_learning_provider_id, FALSE),
                   p.retiring_at IS NOT NULL, p.credential_kind, p.base_url, (p.configuration->'useFor')::text,
                   COALESCE(p.id = d.default_music_generation_provider_id, FALSE),
                   COALESCE(p.id = d.default_sound_effect_generation_provider_id, FALSE),
                   COALESCE(p.id = d.default_reranking_provider_id, FALSE),
                   COALESCE(p.id = d.default_feedback_curation_provider_id, FALSE), p.model, p.configuration::text, p.embedding_dimensions
            FROM providers p
            LEFT JOIN provider_defaults d ON d.owner_user_id IS NOT DISTINCT FROM p.owner_user_id
            WHERE p.id = @id AND p.owner_user_id IS NOT DISTINCT FROM @owner;
            """;
        int oldOrder;
        string existingType;
        bool isDefaultChat;
        bool isDefaultCompaction;
        bool isDefaultMemoryCurator;
        bool isDefaultEmbedding;
        bool isDefaultSpeechToText;
        bool isDefaultTextToSpeech;
        bool isDefaultImageGeneration;
        bool isDefaultSkillLearning;
        bool isDefaultMusicGeneration;
        bool isDefaultSoundEffectGeneration;
        bool isDefaultReranking;
        bool isDefaultFeedbackCuration;
        string credentialKind;
        Uri? currentBaseUrl;
        ProviderUseFor currentUseFor;
        string currentEmbeddingModel;
        string currentConfiguration;
        int? currentDimensions;
        await using (var state = new NpgsqlCommand(stateSql, connection, transaction))
        {
            state.Parameters.AddWithValue("id", providerId);
            state.Parameters.Add(scope.OwnerParameter());
            await using var reader = await state.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.ProviderNotFound();
            oldOrder = reader.GetInt32(0);
            existingType = reader.GetString(1);
            isDefaultChat = reader.GetBoolean(2);
            isDefaultCompaction = reader.GetBoolean(3);
            isDefaultMemoryCurator = reader.GetBoolean(4);
            isDefaultEmbedding = reader.GetBoolean(5);
            isDefaultSpeechToText = reader.GetBoolean(6);
            isDefaultTextToSpeech = reader.GetBoolean(7);
            isDefaultImageGeneration = reader.GetBoolean(8);
            isDefaultSkillLearning = reader.GetBoolean(9);
            if (reader.GetBoolean(10))
                return Results.Conflict(new { error = "This provider is being removed and cannot be changed." });
            credentialKind = reader.GetString(11);
            currentBaseUrl = reader.IsDBNull(12) ? null : new Uri(reader.GetString(12));
            currentUseFor = ProviderUsage.FromStored(reader.IsDBNull(13) ? null : reader.GetString(13));
            isDefaultMusicGeneration = reader.GetBoolean(14);
            isDefaultSoundEffectGeneration = reader.GetBoolean(15);
            isDefaultReranking = reader.GetBoolean(16);
            isDefaultFeedbackCuration = reader.GetBoolean(17);
            // A full PUT can restore an old destination even on a name-only edit.
            // Compare the saved snapshot under the same writer lock as assignment.
            if (request.ExpectedFeedbackCuration is { } expected
                && (expected.Assigned != isDefaultFeedbackCuration
                    || (expected.Assigned && (expected.BaseUrl != currentBaseUrl?.OriginalString || expected.Model != reader.GetString(18)))))
                return Results.Conflict(new
                {
                    code = "feedback_destination_changed",
                    error = "The feedback role or destination changed. Review the current settings before saving again."
                });
            currentConfiguration = reader.GetString(19);
            currentEmbeddingModel = ProviderUsage.OwnModel(currentConfiguration, ProviderPurpose.Embedding) ?? reader.GetString(18);
            currentDimensions = reader.IsDBNull(20) ? null : reader.GetInt32(20);
        }
        if (!string.Equals(existingType, input!.Type, StringComparison.Ordinal))
            return Results.Conflict(new
            {
                error = "Provider plugin type cannot be changed; create a new provider record instead."
            });
        // An update that does not choose Use for keeps the current one (ProviderConfiguration.TryNormalize).
        if (requestedDescriptor.OffersUseFor
            && !TryNormalizeProviderRequest(request, requestedDescriptor, out input, out error, currentUseFor))
            return Invalid(error!);
        var isDefault = isDefaultChat || isDefaultCompaction
            || isDefaultMemoryCurator || isDefaultEmbedding
            || isDefaultSpeechToText || isDefaultTextToSpeech
            || isDefaultImageGeneration || isDefaultSkillLearning
            || isDefaultMusicGeneration || isDefaultSoundEffectGeneration || isDefaultReranking || isDefaultFeedbackCuration;
        // The roles this provider holds, in words, for a refusal that says what to change first.
        string[] heldRoles =
        [
            .. new (bool Held, string Name)[]
            {
                (isDefaultChat, "new conversations"), (isDefaultCompaction, "compaction"), (isDefaultMemoryCurator, "memory curation"),
                (isDefaultSkillLearning, "skill learning"),
                (isDefaultFeedbackCuration, "feedback curation"), (isDefaultEmbedding, "embeddings"), (isDefaultReranking, "reranking"),
                (isDefaultSpeechToText, "speech to text"), (isDefaultTextToSpeech, "text to speech"),
                (isDefaultImageGeneration, "image generation"), (isDefaultMusicGeneration, "music generation"),
                (isDefaultSoundEffectGeneration, "sound effects")
            }.Where(role => role.Held).Select(role => role.Name)
        ];
        var chooseAnother = $"This provider is the default for {string.Join(", ", heldRoles)}. Choose another provider for "
            + (heldRoles.Length == 1 ? "that role" : "those roles")
            + (owner is null ? " in Settings → Connections → Default providers" : " in Account → Providers");
        if (!input!.Enabled && isDefault)
            return Results.Conflict(new { error = $"{chooseAnother} before disabling it." });
        var descriptor = providerPlugins.Get(input.Type);
        ProviderCredentialChange? credential;
        try
        {
            credential = credentials.Prepare(providerId, request.Credential, TakesCredential(descriptor), credentialKind, currentBaseUrl,
                input.BaseUrl is null ? null : new Uri(input.BaseUrl));
        }
        catch (ProviderCredentialRequestException refused) { return refused.ToResult(); }
        // What the embedding model answered stays known while the same model at the same address answers. Otherwise it is
        // asked after the save, or stays unknown until the server can be asked.
        var sameEmbeddings = currentBaseUrl?.AbsoluteUri == input.BaseUrl
            && currentEmbeddingModel == (ProviderUsage.OwnModel(input.ConfigurationJson, ProviderPurpose.Embedding) ?? input.Model);
        var dimensions = input.EmbeddingDimensions ?? (sameEmbeddings ? currentDimensions : null);
        input = input with
        {
            EmbeddingDimensions = dimensions,
            ConfigurationJson = ProviderConfiguration.WithStoredDimensions(input.ConfigurationJson, currentConfiguration, dimensions)
        };
        // Use for included: a provider stays a default only for what its new setting still serves.
        var useFor = input.UseFor;
        if ((isDefaultChat && !descriptor.Supports(ProviderPurpose.Chat, useFor))
            || (isDefaultCompaction && !descriptor.Supports(ProviderPurpose.Compaction, useFor))
            || (isDefaultMemoryCurator && !descriptor.Supports(ProviderPurpose.MemoryCurator, useFor))
            || (isDefaultEmbedding && !descriptor.Supports(ProviderPurpose.Embedding, useFor))
            || (isDefaultSpeechToText && !descriptor.Supports(ProviderPurpose.SpeechToText, useFor))
            || (isDefaultTextToSpeech && !descriptor.Supports(ProviderPurpose.TextToSpeech, useFor))
            || (isDefaultImageGeneration && !descriptor.Supports(ProviderPurpose.ImageGeneration, useFor))
            || (isDefaultMusicGeneration && !descriptor.Supports(ProviderPurpose.MusicGeneration, useFor))
            || (isDefaultSoundEffectGeneration && !descriptor.Supports(ProviderPurpose.SoundEffectGeneration, useFor))
            || (isDefaultReranking && !descriptor.Supports(ProviderPurpose.Reranking, useFor))
            || (isDefaultFeedbackCuration && !descriptor.Supports(ProviderPurpose.FeedbackCuration, useFor))
            || (isDefaultSkillLearning && !descriptor.Supports(ProviderPurpose.SkillLearning, useFor)))
            return Results.Conflict(new { error = $"{chooseAnother} before changing what it is used for." });

        var newOrder = await NormalizeProviderOrderAsync(scope, input.DisplayOrder, true, cancellationToken);
        const string moveSql = """
            UPDATE providers SET display_order = display_order - 1
            WHERE owner_user_id IS NOT DISTINCT FROM @owner AND @new_order > @old_order
              AND display_order > @old_order AND display_order <= @new_order;
            UPDATE providers SET display_order = display_order + 1
            WHERE owner_user_id IS NOT DISTINCT FROM @owner AND @new_order < @old_order
              AND display_order >= @new_order AND display_order < @old_order;
            """;
        await using (var move = new NpgsqlCommand(moveSql, connection, transaction))
        {
            move.Parameters.Add(scope.OwnerParameter());
            move.Parameters.AddWithValue("old_order", oldOrder);
            move.Parameters.AddWithValue("new_order", newOrder);
            await move.ExecuteNonQueryAsync(cancellationToken);
        }
        input = input with { DisplayOrder = newOrder };
        const string updateSql = """
            UPDATE providers SET name=@name, type=@type, base_url=@base_url, model=@model,
                request_timeout_seconds=@timeout, enabled=@enabled, display_order=@display_order,
                embedding_dimensions=@embedding_dimensions, configuration=@configuration::jsonb,
                embedding_space_changed_at=CASE WHEN @same_embeddings THEN embedding_space_changed_at END,
                embedding_previous_dimensions=CASE WHEN @same_embeddings THEN embedding_previous_dimensions END
            WHERE id=@id AND owner_user_id IS NOT DISTINCT FROM @owner;
            """;
        await using var command = ProviderCommand(updateSql, scope, providerId, input);
        command.Parameters.AddWithValue("same_embeddings", sameEmbeddings);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (credential is not null) await ProviderCredentialStore.WriteAsync(connection, transaction, providerId, credential, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        // The base URL is the credential's origin, so any update can change where it applies.
        credentials.Invalidate(providerId);
        if (!sameEmbeddings || dimensions is null || dimensions != currentDimensions)
            await FindDimensionsAfterSaveAsync(registry, purposes, currentIdentity.User.Id, providerId, cancellationToken);
        if (isDefaultEmbedding)
        {
            memoryMaintenance.RequestScheduleScan();
            memoryWakeSignal.Signal();
            // A changed embedding profile starts a backfill sweep (MemoryStore.EnqueueBackfillAsync), once its
            // dimensions are known: the guard asks for the ones that are not.
            memoryStore.RequestEmbeddingSpaceVerification();
        }
        return Results.NoContent();
    }

    internal sealed record ProviderPricing(double? InputPerMillion, double? CachedInputPerMillion,
        double? CacheWriteInputPerMillion, double? OutputPerMillion);
    internal sealed record ProviderPricingRequest(ProviderPricing? Pricing);

    // Usage statistics prices (docs/usage.md), with the provider's own management authority: an Administrator prices a
    // shared provider, a person their own. Changing them changes no call already recorded, and probes nothing.
    private static async Task<IResult> UpdateProviderPricingAsync(Guid providerId, ProviderPricingRequest? request, IConfiguration configuration,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        if (request is null) return Invalid("A pricing body is required.");
        double[]? prices = null;
        if (request.Pricing is { } pricing)
        {
            prices = [pricing.InputPerMillion ?? double.NaN, pricing.CachedInputPerMillion ?? double.NaN,
                pricing.CacheWriteInputPerMillion ?? double.NaN, pricing.OutputPerMillion ?? double.NaN];
            if (prices.Any(price => !double.IsFinite(price) || price < 0 || price > ProviderCallContract.MaximumPricePerMillion))
                return Invalid($"Each price must be a number from 0 to {ProviderCallContract.MaximumPricePerMillion} (USD per million tokens).");
        }
        var connectionString = configuration.GetConnectionString("Postgres")!;
        var (refusal, owner) = await AuthorizeProviderManagementAsync(providerId, connectionString, currentIdentity, cancellationToken);
        if (refusal is not null) return refusal;
        await using var scope = await ProviderWriteScope.OpenAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE providers SET price_input_per_million=@input, price_cached_input_per_million=@cached,
                price_cache_write_input_per_million=@cache_write, price_output_per_million=@output
            WHERE id=@id AND owner_user_id IS NOT DISTINCT FROM @owner
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.Add(scope.OwnerParameter());
        string[] names = ["input", "cached", "cache_write", "output"];
        for (var index = 0; index < names.Length; index++)
            command.Parameters.Add(new NpgsqlParameter(names[index], NpgsqlTypes.NpgsqlDbType.Numeric)
            {
                Value = prices is null ? DBNull.Value : (decimal)prices[index]
            });
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return ApiErrors.ProviderNotFound();
        await scope.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    // One registry at a time: an Administrator orders the shared catalog, a person their own native configurations.
    private static async Task<IResult> ReorderProvidersAsync(ReorderProvidersRequest request, IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        if (request.ProviderIds is null || request.ProviderIds.Count == 0 || request.ProviderIds.Distinct().Count() != request.ProviderIds.Count)
            return Invalid("Provider ids must be a non-empty list without duplicates.");
        var connectionString = configuration.GetConnectionString("Postgres")!;
        var (refusal, owner) = await AuthorizeProviderManagementAsync(request.ProviderIds[0], connectionString, currentIdentity, cancellationToken);
        if (refusal is not null) return refusal;
        await using var scope = await ProviderWriteScope.OpenAsync(connectionString, owner, cancellationToken);
        var connection = scope.Connection;
        var transaction = scope.Transaction;
        await using var count = new NpgsqlCommand("SELECT count(*), count(*) FILTER (WHERE id=ANY(@ids)) FROM providers WHERE owner_user_id IS NOT DISTINCT FROM @owner", connection, transaction);
        count.Parameters.Add(scope.OwnerParameter()); count.Parameters.AddWithValue("ids", request.ProviderIds.ToArray());
        await using (var reader = await count.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            var total = reader.GetInt64(0);
            var ownedRequested = reader.GetInt64(1);
            if (ownedRequested != request.ProviderIds.Count) return ApiErrors.ProviderNotFound();
            if (total != request.ProviderIds.Count) return Invalid("Provider ids must contain the complete provider set.");
        }
        const string sql = "UPDATE providers p SET display_order=x.ord-1 FROM unnest(@ids::uuid[]) WITH ORDINALITY x(id,ord) WHERE p.id=x.id AND p.owner_user_id IS NOT DISTINCT FROM @owner";
        await using var command = new NpgsqlCommand(sql, connection, transaction); command.Parameters.AddWithValue("ids", request.ProviderIds.ToArray()); command.Parameters.Add(scope.OwnerParameter());
        await command.ExecuteNonQueryAsync(cancellationToken); await scope.CommitAsync(cancellationToken); return Results.NoContent();
    }

    private static async Task<IResult> SetPersonalChatPreferenceAsync(Guid providerId, IConfiguration configuration, ProviderPluginDescriptorCatalog providerPlugins, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        await using var scope = await ProviderWriteScope.OpenAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        await using (var state = new NpgsqlCommand(
            "SELECT enabled, type, (configuration->'useFor')::text FROM providers WHERE id=@id AND (owner_user_id IS NULL OR owner_user_id=@owner) AND retiring_at IS NULL FOR SHARE",
            scope.Connection, scope.Transaction))
        {
            state.Parameters.AddWithValue("id", providerId);
            state.Parameters.Add(scope.OwnerParameter());
            await using var reader = await state.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.ProviderNotFound();
            if (!reader.GetBoolean(0)) return Results.Conflict(new { error = "A disabled provider cannot be selected as a default." });
            if (!providerPlugins.TryGet(reader.GetString(1), out var descriptor)
                || !descriptor.Supports(ProviderPurpose.Chat, ProviderUsage.FromStored(reader.IsDBNull(2) ? null : reader.GetString(2))))
                return Results.Conflict(new { error = PurposeNotServed });
        }
        await using var command = new NpgsqlCommand("""
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id) VALUES (@owner, @id)
            ON CONFLICT (owner_user_id) DO UPDATE SET default_chat_provider_id=EXCLUDED.default_chat_provider_id
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.Add(scope.OwnerParameter());
        await command.ExecuteNonQueryAsync(cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ClearPersonalChatPreferenceAsync(IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM provider_defaults WHERE owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return Results.NoContent();
    }

    private static Task<IResult> SetInstanceDefaultChatProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.Chat, c, p, a, t);
    private static Task<IResult> SetDefaultSkillLearningProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.SkillLearning, c, p, a, t);
    private static Task<IResult> SetDefaultCompactionProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.Compaction, c, p, a, t);
    private static Task<IResult> SetDefaultMemoryCuratorProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.MemoryCurator, c, p, a, t);
    private static async Task<IResult> SetDefaultEmbeddingProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a,
        IProviderRegistryReader registry, ProviderPurposeCheck purposes, CurrentIdentity identity, MemoryMaintenanceCoordinator m, MemoryWikiWakeSignal w, MemoryIndexWakeSignal index, CancellationToken t)
    {
        // Its server is asked first: memory search needs the dimensions, and one that says it makes no embeddings is
        // refused now instead of failing later. One that merely does not answer now may hold the role once it is known.
        if (await registry.GetAsync(identity.User.Id, providerId, t) is { Enabled: true, OwnerUserId: null } provider
            && p.TryGet(provider.Type, out var descriptor) && descriptor.Supports(ProviderPurpose.Embedding, provider.UseFor))
        {
            var answer = await purposes.CheckEmbeddingsAsync(provider, t);
            if (answer.Status == ProviderPurposeResult.Refused || answer.Dimensions is null)
                return Results.Conflict(new { error = $"This provider was not made the default for embeddings. {answer.Detail}" });
        }
        return await SetDefaultAsync(providerId, ProviderPurpose.Embedding, c, p, a, t, () =>
        {
            m.RequestScheduleScan();
            w.Signal();
            index.Signal();
        });
    }
    private static Task<IResult> SetDefaultSpeechToTextProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.SpeechToText, c, p, a, t);
    private static Task<IResult> SetDefaultTextToSpeechProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.TextToSpeech, c, p, a, t);
    private static Task<IResult> SetDefaultImageGenerationProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.ImageGeneration, c, p, a, t);
    private static Task<IResult> SetDefaultMusicGenerationProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.MusicGeneration, c, p, a, t);
    private static Task<IResult> SetDefaultSoundEffectGenerationProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.SoundEffectGeneration, c, p, a, t);
    private static Task<IResult> SetDefaultRerankingProviderAsync(Guid providerId, IConfiguration c, ProviderPluginDescriptorCatalog p, ProviderAdapterCatalog a, CancellationToken t) => SetDefaultAsync(providerId, ProviderPurpose.Reranking, c, p, a, t);

    // The administrator sees the saved destination before assigning curation. Compare it under
    // the registry writer lock so another administrator's edit cannot redirect that approval.
    internal sealed record FeedbackDestination(string? Name, string? Type, string? Model, string? BaseUrl, bool? LeavesNetwork);

    private static Task<IResult> SetDefaultFeedbackCurationProviderAsync(Guid providerId, FeedbackDestination? destination,
        IConfiguration configuration, ProviderPluginDescriptorCatalog plugins, ProviderAdapterCatalog adapters,
        FeedbackCurationWakeSignal wake, CancellationToken token) =>
        SetDefaultAsync(providerId, ProviderPurpose.FeedbackCuration, configuration, plugins, adapters, token, wake.Signal, destination);

    // The instance defaults name shared services with the required capability only (spec 9.2.1). Choosing one
    // also ends an explicit unavailable state for that role.
    private static async Task<IResult> SetDefaultAsync(Guid providerId, ProviderPurpose purpose, IConfiguration configuration,
        ProviderPluginDescriptorCatalog providerPlugins, ProviderAdapterCatalog providerAdapters, CancellationToken cancellationToken,
        Action? afterCommit = null, FeedbackDestination? destination = null)
    {
        var (column, role) = DefaultColumn(purpose);
        await using var scope = await ProviderWriteScope.OpenAsync(configuration.GetConnectionString("Postgres")!, null, cancellationToken);
        var connection = scope.Connection;
        var transaction = scope.Transaction;
        await using (var state = new NpgsqlCommand("""
            SELECT id, owner_user_id, name, type, base_url, model,
                   request_timeout_seconds, enabled, display_order,
                   embedding_dimensions, configuration::text
            FROM providers WHERE id=@id AND owner_user_id IS NULL AND retiring_at IS NULL
            """, connection, transaction))
        {
            state.Parameters.AddWithValue("id", providerId);
            await using var reader = await state.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.ProviderNotFound();
            var provider = ProviderConfig.Read(reader);
            if (!provider.Enabled) return Results.Conflict(new { error = "A disabled provider cannot be selected as a default." });
            if (destination is not null && (provider.Name != destination.Name || provider.Type != destination.Type
                || provider.Model != destination.Model || provider.BaseUrl?.OriginalString != destination.BaseUrl
                || FeedbackCurationProvider.LeavesNetwork(provider.BaseUrl?.OriginalString) != destination.LeavesNetwork))
                return Results.Conflict(new
                {
                    code = "feedback_destination_changed",
                    error = "The feedback provider changed. Review the saved destination and select it again."
                });
            if (!providerPlugins.TryGet(provider.Type, out var descriptor)
                || !descriptor.Supports(purpose, provider.UseFor))
                return Results.Conflict(new { error = PurposeNotServed });
            // Changed since its server was asked.
            if (purpose == ProviderPurpose.Embedding)
            {
                try
                {
                    _ = ProviderResultContract.ValidateEmbeddingDimensions(
                        providerAdapters.ResolveCapability<IProviderEmbeddingCapability>(provider.Type)
                            .GetDimensions(provider));
                }
                catch (Exception exception) when (exception is
                           InvalidOperationException or ArgumentOutOfRangeException)
                {
                    return Results.Conflict(new { error = "The number of embedding dimensions is not known yet. Try again." });
                }
            }
        }
        await using var command = new NpgsqlCommand(
            $"UPDATE provider_defaults SET {column}=@id, unavailable_default_roles=array_remove(unavailable_default_roles, @role) WHERE owner_user_id IS NULL",
            connection, transaction);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("role", role);
        RequireInstanceDefaultsRow(await command.ExecuteNonQueryAsync(cancellationToken));
        await scope.CommitAsync(cancellationToken);
        afterCommit?.Invoke();
        return Results.NoContent();
    }

    private const string PurposeNotServed =
        "This provider cannot hold that default: its type, or its Use for setting, does not include the purpose. Change Use for on the provider, or choose another provider.";

    private static (string Column, string Role) DefaultColumn(ProviderPurpose purpose) => purpose switch
    {
        ProviderPurpose.Chat => ("default_chat_provider_id", ProviderDefaultRoles.InstanceChatRole),
        ProviderPurpose.SkillLearning => ("default_skill_learning_provider_id", "skill_learning"),
        ProviderPurpose.Compaction => ("default_compaction_provider_id", "compaction"),
        ProviderPurpose.MemoryCurator => ("default_memory_curator_provider_id", "memory_curator"),
        ProviderPurpose.Embedding => ("default_embedding_provider_id", "embedding"),
        ProviderPurpose.SpeechToText => ("default_speech_to_text_provider_id", "speech_to_text"),
        ProviderPurpose.TextToSpeech => ("default_text_to_speech_provider_id", "text_to_speech"),
        ProviderPurpose.ImageGeneration => ("default_image_generation_provider_id", "image_generation"),
        ProviderPurpose.MusicGeneration => ("default_music_generation_provider_id", "music_generation"),
        ProviderPurpose.SoundEffectGeneration => ("default_sound_effect_generation_provider_id", "sound_effect_generation"),
        ProviderPurpose.Reranking => ("default_reranking_provider_id", "reranking"),
        ProviderPurpose.FeedbackCuration => ("default_feedback_curation_provider_id", "feedback_curation"),
        _ => throw new ArgumentOutOfRangeException(nameof(purpose))
    };

    private static Task<IResult> ClearInstanceDefaultChatProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.Chat, c, t);
    private static Task<IResult> ClearDefaultCompactionProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.Compaction, c, t);
    private static Task<IResult> ClearDefaultSkillLearningProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.SkillLearning, c, t);
    private static Task<IResult> ClearDefaultMemoryCuratorProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.MemoryCurator, c, t);
    private static Task<IResult> ClearDefaultSpeechToTextProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.SpeechToText, c, t);
    private static Task<IResult> ClearDefaultTextToSpeechProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.TextToSpeech, c, t);
    private static Task<IResult> ClearDefaultImageGenerationProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.ImageGeneration, c, t);
    private static Task<IResult> ClearDefaultMusicGenerationProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.MusicGeneration, c, t);
    private static Task<IResult> ClearDefaultSoundEffectGenerationProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.SoundEffectGeneration, c, t);
    private static Task<IResult> ClearDefaultRerankingProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.Reranking, c, t);
    private static Task<IResult> ClearDefaultFeedbackCurationProviderAsync(IConfiguration c, CancellationToken t) => ClearDefaultAsync(ProviderPurpose.FeedbackCuration, c, t);

    private static async Task<IResult> ClearDefaultAsync(ProviderPurpose purpose, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var (column, role) = DefaultColumn(purpose);
        await using var scope = await ProviderWriteScope.OpenAsync(configuration.GetConnectionString("Postgres")!, null, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"UPDATE provider_defaults SET {column}=NULL, unavailable_default_roles=array_remove(unavailable_default_roles, @role) WHERE owner_user_id IS NULL",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("role", role);
        RequireInstanceDefaultsRow(await command.ExecuteNonQueryAsync(cancellationToken));
        await scope.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    // The migration guarantees this row. Its absence is a broken schema, never a default that was saved.
    private static void RequireInstanceDefaultsRow(int updated)
    {
        if (updated != 1) throw new InvalidOperationException("The instance provider defaults row is missing.");
    }

    private static async Task<IResult> GetProviderStatusAsync(
        Guid providerId,
        IProviderRegistryReader store,
        ProviderAdapterCatalog providerAdapters,
        INativeProviderMetadata nativeStatuses,
        ProviderPurposeCheck purposeCheck,
        CurrentIdentity currentIdentity,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var provider = await store.GetAsync(currentIdentity.User.Id, providerId, cancellationToken);
        if (provider is null) return ApiErrors.ProviderNotFound();
        // A status read is passive, so a native provider answers from last-known metadata and wakes nothing (spec 9.2.4).
        if (ProviderScope.IsNative(provider.Type))
        {
            var known = await nativeStatuses.ReadAsync(currentIdentity.User.Id, provider.Type, cancellationToken);
            return Results.Ok(new { providerId, status = NativeAccountMetadata.StatusOf(known), verifiedAt = known?.AccountVerifiedAt, metadata = (ProviderMetadata?)null });
        }

        try
        {
            var health = ProviderResultContract.Validate(await providerAdapters
                .ResolveCapability<IProviderHealthCapability>(provider.Type)
                .GetHealthAsync(provider, cancellationToken));
            ProviderMetadata? metadata = null;
            // A provider for reranking alone takes no prompts, so it has no prompt metadata to read.
            if (provider.UseFor != ProviderUseFor.Reranking
                && providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(
                    provider.Type, out var promptMetrics))
            {
                try
                {
                    metadata = ProviderResultContract.Validate(
                        await promptMetrics!.GetMetadataAsync(provider, cancellationToken));
                }
                catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(
                           exception, cancellationToken))
                { }
            }
            // A provider that just answered here need not wait for its outage's next scheduled attempt (up to 90 s):
            // the prober checks now, so runs paused for it resume and the outage list agrees with this answer.
            if (health.State == ProviderHealthState.Reachable)
                httpContext.RequestServices.GetService<ProviderOutageTracker>()?.ProviderChanged(providerId);
            // Whether it really does what it is used for besides conversations, for whoever can change that. A health route
            // and a model list do not say.
            var purposes = health.State == ProviderHealthState.Reachable && IsAdministrator(currentIdentity)
                ? await purposeCheck.CheckAsync(provider, cancellationToken) : [];
            return Results.Ok(new
            {
                providerId,
                status = health.Status,
                // Why it is not reachable, for Settings (ProviderHealthStatus.Detail); null otherwise.
                detail = health.Detail,
                metadata,
                purposes
            });
        }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(
                   exception, cancellationToken))
        {
            return Results.Json(
                new { error = "Provider health capability is unavailable." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> GetProviderModelsAsync(
        Guid providerId,
        HttpRequest request,
        IProviderRegistryReader store,
        ProviderAdapterCatalog providerAdapters,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var provider = await store.GetAsync(currentIdentity.User.Id, providerId, cancellationToken);
        if (provider is null) return ApiErrors.ProviderNotFound();

        var discoveryProvider = provider;
        if (request.Query.TryGetValue("model", out var requestedModels))
        {
            if (requestedModels.Count != 1
                || string.IsNullOrWhiteSpace(requestedModels[0])
                || !TextBounds.IsPersistable(requestedModels[0]!)
                || requestedModels[0]!.Length > ProviderConfig.MaxModelLength
                || requestedModels[0] != requestedModels[0]!.Trim())
                return Invalid("Model must contain 1 to 500 characters without leading or trailing whitespace.");
            discoveryProvider = provider with { Model = requestedModels[0]! };
        }

        try
        {
            // A native catalog is last-known here: this read is passive for every kind that has one (spec 9.2.4).
            var models = (await providerAdapters.ListModelsAsync(discoveryProvider, cancellationToken))
                .Select(model => ProviderModelResponse.FromProviderModel(model, provider.ConfigurationJson))
                .ToArray();

            return Results.Ok(new ProviderModelsResponse(
                provider.Id, provider.Type, "available", null, models, ComposerMediaLimits.Current));
        }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            return ProviderModelsUnavailable(provider, ProviderScope.IsNative(provider.Type)
                ? "Refresh this provider in Account to list its models." : "Provider model catalog is unavailable.");
        }
    }

    private static async Task<IResult> DiscoverProviderModelsAsync(
        ProviderMutationRequest request,
        ProviderPluginDescriptorCatalog providerPlugins,
        ProviderAdapterCatalog providerAdapters,
        ProviderCredentialStore credentials,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (!providerPlugins.TryGet(request.Type, out var descriptor)) return Invalid("Provider type is not installed.");
        // A shared kind probes a caller-supplied endpoint, so it is shared-provider management.
        if (!ProviderScope.IsNative(descriptor.Type) && !IsAdministrator(currentIdentity)) return AdministratorRequired();
        var discoveryRequest = request with
        {
            Name = "Model discovery",
            Model = string.IsNullOrEmpty(request.Model) ? "model-discovery" : request.Model,
            Enabled = true,
            DisplayOrder = 0
        };
        if (!TryNormalizeProviderRequest(discoveryRequest, descriptor, out var input, out var error)) return Invalid(error!);
        ProviderCredentialBinding? credential;
        try
        {
            credential = await credentials.ForDiscoveryAsync(request.ProviderId, request.Credential, TakesCredential(descriptor),
                input!.BaseUrl is null ? null : new Uri(input.BaseUrl), cancellationToken);
        }
        catch (ProviderCredentialRequestException refused) { return refused.ToResult(); }
        // The kept credential cannot be read (no key, another key): nothing is sent, and the reason names the fix.
        catch (ProviderCredentialUnavailableException unavailable)
        {
            return Results.Ok(new ProviderModelsResponse(Guid.Empty, descriptor.Type, "unavailable", unavailable.Message, []));
        }
        // An unsaved form's credential is lent under a fresh id for this discovery only.
        using var lease = credential is null ? null : credentials.Lend(credential);
        var provider = new ProviderConfig(lease?.Id ?? Guid.Empty, ProviderScope.IsNative(input.Type) ? currentIdentity.User.Id : null, input.Name, input.Type,
            input.BaseUrl is null ? null : new Uri(input.BaseUrl), input.Model,
            TimeSpan.FromSeconds(input.RequestTimeoutSeconds), true, 0, input.EmbeddingDimensions, input.ConfigurationJson);
        try
        {
            // Discovery is an explicit request, so a native kind wakes its owner's runtime to answer it.
            if (providerAdapters.TryResolveCapability<IProviderLiveRefreshCapability>(provider.Type, out var live))
            {
                var refreshed = await live!.RefreshAsync(provider, cancellationToken);
                if (refreshed.Models is null)
                    return Results.Ok(new ProviderModelsResponse(Guid.Empty, provider.Type, "unavailable", "Provider model catalog is unavailable.", []));
                return Results.Ok(new
                {
                    providerId = Guid.Empty,
                    providerType = provider.Type,
                    availability = "available",
                    error = (string?)null,
                    models = refreshed.Models.Select(ProviderModelResponse.FromProviderModel).ToArray(),
                    connectionStatus = new ProviderHealthStatus(refreshed.Authentication.Authenticated
                        ? ProviderHealthState.Reachable : ProviderHealthState.Unavailable).Status
                });
            }
            var models = (await providerAdapters.ListModelsAsync(provider, cancellationToken)).Select(ProviderModelResponse.FromProviderModel).ToArray();
            string? connectionStatus = null;
            if (providerAdapters.TryResolveCapability<IProviderHealthCapability>(provider.Type, out var health))
            {
                try
                {
                    connectionStatus = ProviderResultContract.Validate(
                        await health!.GetHealthAsync(provider, cancellationToken)).Status;
                }
                catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
                {
                    connectionStatus = "unavailable";
                }
            }
            return Results.Ok(new
            {
                providerId = Guid.Empty,
                providerType = provider.Type,
                availability = "available",
                error = (string?)null,
                models,
                connectionStatus
            });
        }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            // The form's own connection settings were tried (an Administrator's, not yet saved): say what to check.
            return Results.Ok(new ProviderModelsResponse(Guid.Empty, provider.Type, "unavailable",
                "No model list could be read from this server. Check the address and the authentication, and that the server is running; you can also type the model's name.", []));
        }
    }

    private static async Task<IResult> GetProviderCapabilitiesAsync(
        Guid providerId,
        IProviderRegistryReader store,
        ProviderAdapterCatalog providerAdapters,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var provider = await store.GetAsync(
            currentIdentity.User.Id, providerId, cancellationToken);
        if (provider is null) return ApiErrors.ProviderNotFound();

        var plugin = providerAdapters.ResolvePlugin(provider.Type);
        var declared = providerAdapters.GetDescriptor(provider.Type).Capabilities;
        var verified = ProviderCapabilities.None;
        var unavailable = provider.Enabled ? ProviderCapabilities.None : declared;
        var notes = new List<string>();
        // A native adapter answers every one of these from last-known metadata, so this read stays passive (spec 9.2.4).
        if (provider.Enabled)
        {
            if (plugin is IProviderHealthCapability health)
            {
                try
                {
                    var status = ProviderResultContract.Validate(
                        await health.GetHealthAsync(provider, cancellationToken));
                    if (status.State == ProviderHealthState.Reachable)
                        verified |= ProviderCapabilities.Health;
                    else if (status.State == ProviderHealthState.Unverified)
                        notes.Add("Health: not checked. Refresh to verify.");
                    else
                    {
                        unavailable |= ProviderCapabilities.Health;
                        notes.Add($"Health: {status.Status}.");
                    }
                }
                catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(
                           exception, cancellationToken))
                {
                    unavailable |= ProviderCapabilities.Health;
                    notes.Add("Health probe was unavailable.");
                }
            }

            if (plugin is IProviderModelCatalogCapability)
            {
                try
                {
                    _ = await providerAdapters.ListModelsAsync(provider, cancellationToken);
                    verified |= ProviderCapabilities.ModelCatalog;
                }
                catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(
                           exception, cancellationToken))
                {
                    unavailable |= ProviderCapabilities.ModelCatalog;
                    notes.Add("Model catalog was unavailable.");
                }
            }

            // A provider for embeddings or reranking only takes no chat prompts, so it has no prompt metrics to probe.
            if (plugin is IProviderPromptMetricsCapability && !ProviderUsage.ServesConversations(provider.UseFor))
                notes.Add("Prompt metrics: not checked; this provider is not used for conversations.");
            else if (plugin is IProviderPromptMetricsCapability promptMetrics)
            {
                try
                {
                    var metadata = ProviderResultContract.Validate(
                        await promptMetrics.GetOrchestrationMetadataAsync(
                            provider, cancellationToken));
                    if (metadata.Capability.State == ProviderContextState.Available
                        && metadata.Compatibility.State == ProviderCompatibilityState.Compatible)
                        verified |= ProviderCapabilities.PromptMetrics;
                    else
                    {
                        unavailable |= ProviderCapabilities.PromptMetrics;
                        notes.Add(metadata.Compatibility.Detail
                            ?? "Prompt metrics were unavailable or incompatible.");
                    }
                }
                catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(
                           exception, cancellationToken))
                {
                    unavailable |= ProviderCapabilities.PromptMetrics;
                    notes.Add("Prompt metrics were unavailable.");
                }
            }

            if (plugin is IProviderAuthenticationCapability authentication)
            {
                try
                {
                    var status = ProviderResultContract.Validate(
                        await authentication.GetAuthenticationStatusAsync(
                            provider, cancellationToken));
                    if (!status.Known)
                        notes.Add("Authentication: not checked. Refresh to verify.");
                    else if (status.Authenticated)
                        verified |= ProviderCapabilities.Authentication;
                    else
                    {
                        unavailable |= ProviderCapabilities.Authentication;
                        notes.Add("Provider authentication is required.");
                    }
                }
                catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(
                           exception, cancellationToken))
                {
                    unavailable |= ProviderCapabilities.Authentication;
                    notes.Add("Authentication status was unavailable.");
                }
            }
        }

        return Results.Ok(new ProviderCapabilityResponse(
            provider.Id,
            provider.Type,
            declared,
            verified,
            unavailable,
            declared & ~(verified | unavailable),
            notes));
    }

    private static IResult ProviderModelsUnavailable(ProviderConfig provider, string error) =>
        Results.Ok(new ProviderModelsResponse(
            provider.Id, provider.Type, "unavailable", error, []));

    private static async Task<IResult> SwitchConversationProviderAsync(Guid conversationId, Guid providerId, IConfiguration configuration, ProviderPluginDescriptorCatalog providerPlugins, CurrentIdentity currentIdentity, AssistantDeltaBroadcaster deltaBroadcaster, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockProviderRegistryAsync(connection, transaction, currentIdentity.User.Id, cancellationToken);
        await using (var conversation = new NpgsqlCommand("SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE", connection, transaction))
        {
            conversation.Parameters.AddWithValue("conversation", conversationId);
            conversation.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            if (await conversation.ExecuteScalarAsync(cancellationToken) is null) return ApiErrors.NotFound("conversation");
        }
        await using (var active = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner AND status IN ('queued','running'))", connection, transaction))
        {
            active.Parameters.AddWithValue("conversation", conversationId);
            active.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            if ((bool)(await active.ExecuteScalarAsync(cancellationToken))!)
                return Results.Conflict(new { error = "Conversation has queued or running work." });
        }
        string providerModel;
        await using (var provider = new NpgsqlCommand("SELECT enabled, model, type, (configuration->'useFor')::text FROM providers WHERE id=@provider AND (owner_user_id IS NULL OR owner_user_id=@owner) FOR SHARE", connection, transaction))
        {
            provider.Parameters.AddWithValue("provider", providerId);
            provider.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            await using var reader = await provider.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.ProviderNotFound();
            if (!reader.GetBoolean(0)) return Results.Conflict(new { error = "A disabled provider cannot be selected for a conversation." });
            if (!providerPlugins.TryGet(reader.GetString(2), out var descriptor)
                || !descriptor.Supports(ProviderPurpose.Chat, ProviderUsage.FromStored(reader.IsDBNull(3) ? null : reader.GetString(3))))
                return Results.Conflict(new { error = ProviderUsage.NotForConversations });
            providerModel = reader.GetString(1);
        }
        await using (var command = new NpgsqlCommand("""
            UPDATE conversations
            SET selected_model = CASE
                    WHEN provider_id IS DISTINCT FROM @provider THEN @model
                    ELSE selected_model
                END,
                reasoning_effort = CASE
                    WHEN provider_id IS DISTINCT FROM @provider THEN NULL
                    ELSE reasoning_effort
                END,
                provider_id = @provider
            WHERE id = @conversation AND owner_user_id = @owner
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("provider", providerId);
            command.Parameters.AddWithValue("model", providerModel);
            command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        return Results.NoContent();
    }

    private static async Task<IResult> SelectConversationProviderAsync(
        Guid conversationId,
        ConversationProviderSelectionRequest request,
        IConfiguration configuration,
        IProviderRegistryReader providerStore,
        ProviderAdapterCatalog providerAdapters,
        ProviderPluginDescriptorCatalog providerPlugins,
        CurrentIdentity currentIdentity,
        AssistantDeltaBroadcaster deltaBroadcaster,
        CancellationToken cancellationToken)
    {
        if (request.ProviderId == Guid.Empty) return Invalid("Provider ID is required.");
        if (string.IsNullOrWhiteSpace(request.Model)
            || !TextBounds.IsPersistable(request.Model) || request.Model.Length > 500
            || request.Model != request.Model.Trim())
            return Invalid("Model must contain 1 to 500 characters without leading or trailing whitespace.");
        if (request.ReasoningEffort is not null
            && (string.IsNullOrWhiteSpace(request.ReasoningEffort)
                || !TextBounds.IsPersistable(request.ReasoningEffort) || request.ReasoningEffort.Length > 100
                || request.ReasoningEffort != request.ReasoningEffort.Trim()))
            return Invalid("Reasoning effort must be null or contain 1 to 100 characters without leading or trailing whitespace.");

        var discoveredProvider = await providerStore.GetAsync(
            currentIdentity.User.Id, request.ProviderId, cancellationToken);
        if (discoveredProvider is null) return ApiErrors.ProviderNotFound();
        if (!discoveredProvider.Enabled)
            return Results.Conflict(new { error = "A disabled provider cannot be selected for a conversation." });
        if (!providerPlugins.TryGet(discoveredProvider.Type, out var descriptor)
            || !descriptor.Supports(ProviderPurpose.Chat, discoveredProvider.UseFor))
            return Results.Conflict(new { error = ProviderUsage.NotForConversations });
        if (request.ReasoningEffort is not null
            && !descriptor.Supports(ProviderCapabilities.ReasoningEffortSelection))
            return Invalid("This provider does not support reasoning-effort selection.");

        IReadOnlyList<ProviderModel> models;
        try
        {
            models = await providerAdapters.ListModelsAsync(
                discoveredProvider with { Model = request.Model }, cancellationToken);
        }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            return Results.Json(
                new { error = "Provider model catalog is unavailable; explicit model or reasoning selection was not changed." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var selectedModel = models.SingleOrDefault(model =>
            string.Equals(model.Id, request.Model, StringComparison.Ordinal));
        if (selectedModel is null)
            return Invalid("The selected model is not present in the provider model catalog.");
        var reasoningEffort = selectedModel.CanonicalReasoningEffort(request.ReasoningEffort);
        if (reasoningEffort is not null
            && (selectedModel.SupportedReasoningEfforts is null
                || !selectedModel.SupportedReasoningEfforts.Contains(
                    reasoningEffort, StringComparer.Ordinal)))
            return Invalid("The selected reasoning effort is not supported by the selected model.");

        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockProviderRegistryAsync(connection, transaction, currentIdentity.User.Id, cancellationToken);
        await using (var conversation = new NpgsqlCommand(
            "SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE",
            connection, transaction))
        {
            conversation.Parameters.AddWithValue("conversation", conversationId);
            conversation.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            if (await conversation.ExecuteScalarAsync(cancellationToken) is null) return ApiErrors.NotFound("conversation");
        }
        await using (var active = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner AND status IN ('queued','running'))",
            connection, transaction))
        {
            active.Parameters.AddWithValue("conversation", conversationId);
            active.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            if ((bool)(await active.ExecuteScalarAsync(cancellationToken))!)
                return Results.Conflict(new { error = "Conversation has queued or running work." });
        }
        await using (var provider = new NpgsqlCommand(
            "SELECT enabled, type, base_url, model, request_timeout_seconds, configuration::text FROM providers WHERE id=@provider AND (owner_user_id IS NULL OR owner_user_id=@owner) FOR SHARE",
            connection, transaction))
        {
            provider.Parameters.AddWithValue("provider", request.ProviderId);
            provider.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            await using var reader = await provider.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.ProviderNotFound();
            if (!reader.GetBoolean(0))
                return Results.Conflict(new { error = "A disabled provider cannot be selected for a conversation." });
            var baseUrl = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (!string.Equals(reader.GetString(1), discoveredProvider.Type, StringComparison.Ordinal)
                || !string.Equals(baseUrl, discoveredProvider.BaseUrl?.AbsoluteUri, StringComparison.Ordinal)
                || !string.Equals(reader.GetString(3), discoveredProvider.Model, StringComparison.Ordinal)
                || reader.GetInt32(4) != (int)discoveredProvider.RequestTimeout.TotalSeconds
                || !string.Equals(reader.GetString(5), discoveredProvider.ConfigurationJson,
                    StringComparison.Ordinal))
                return Results.Conflict(new { error = "Provider configuration changed during model discovery; retry the selection." });
        }

        ConversationResponse response;
        await using (var command = new NpgsqlCommand($"""
            UPDATE conversations c
            SET provider_id = @provider,
                selected_model = @model,
                reasoning_effort = @reasoning_effort
            FROM providers p
            WHERE c.id=@conversation AND c.owner_user_id=@owner
              AND p.id=@provider AND (p.owner_user_id IS NULL OR p.owner_user_id=@owner)
            RETURNING c.id, c.owner_user_id, c.agent_id, c.title,
                      c.provider_id, p.name, c.selected_model, c.reasoning_effort,
                      (SELECT cc.project_id FROM coding_conversations cc WHERE cc.conversation_id = c.id),
                      (SELECT t.parent_conversation_id FROM team_members t WHERE t.conversation_id = c.id),
                      {ChannelChatterEndpoints.ChatterConversationSql}, {ConversationOrigin.ColumnsSql("c")}
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("provider", request.ProviderId);
            command.Parameters.AddWithValue("model", request.Model!);
            command.Parameters.Add("reasoning_effort", NpgsqlDbType.Text).Value =
                (object?)reasoningEffort ?? DBNull.Value;
            command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("conversation");
            response = ReadConversationResponse(reader) with { ChannelChatter = reader.GetBoolean(10), BranchedFrom = ConversationOrigin.Read(reader, 11) };
        }
        await transaction.CommitAsync(cancellationToken);
        deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        return Results.Ok(response);
    }

    private static NpgsqlCommand ProviderCommand(string sql, ProviderWriteScope scope, Guid id, ProviderConfigInput input)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction); command.Parameters.AddWithValue("id", id); command.Parameters.Add(scope.OwnerParameter());
        command.Parameters.AddWithValue("name", input.Name); command.Parameters.AddWithValue("type", input.Type); command.Parameters.AddWithValue("base_url", (object?)input.BaseUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("model", input.Model); command.Parameters.AddWithValue("timeout", input.RequestTimeoutSeconds); command.Parameters.AddWithValue("enabled", input.Enabled); command.Parameters.AddWithValue("display_order", input.DisplayOrder);
        command.Parameters.AddWithValue("embedding_dimensions", (object?)input.EmbeddingDimensions ?? DBNull.Value);
        command.Parameters.Add("configuration", NpgsqlDbType.Jsonb).Value = input.ConfigurationJson;
        return command;
    }

    private static async Task LockProviderRegistryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<int> NormalizeProviderOrderAsync(
        ProviderWriteScope scope,
        int requestedOrder,
        bool updating,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM providers WHERE owner_user_id IS NOT DISTINCT FROM @owner", scope.Connection, scope.Transaction);
        command.Parameters.Add(scope.OwnerParameter());
        var count = checked((int)(long)(await command.ExecuteScalarAsync(cancellationToken))!);
        return Math.Min(requestedOrder, updating ? count - 1 : count);
    }

    private static ProviderResponse ReadProviderResponse(NpgsqlDataReader r, ProviderPluginDescriptorCatalog plugins, ProviderCredentialStore credentials)
    {
        plugins.TryGet(r.GetString(3), out var descriptor);
        return new(
            r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetString(2), r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetInt32(6),
            r.GetBoolean(7), r.GetInt32(8), r.IsDBNull(9) ? null : r.GetInt32(9),
            ProviderUsage.ApiConfiguration(descriptor, r.GetString(10)),
            r.GetBoolean(11), r.GetBoolean(12), r.GetBoolean(13), r.GetBoolean(14),
            r.GetBoolean(15), r.GetBoolean(16), r.GetBoolean(17), r.GetBoolean(18), r.GetBoolean(19),
            credentials.Summarize(r.GetGuid(0), r.GetString(20), r.IsDBNull(21) ? null : r.GetFieldValue<byte[]>(21)),
            ProviderUsage.ApiValue(descriptor, r.GetString(10)), r.GetBoolean(22), r.GetBoolean(23), r.GetBoolean(24), r.GetBoolean(25),
            FeedbackCurationProvider.LeavesNetwork(r.IsDBNull(4) ? null : r.GetString(4)),
            r.IsDBNull(26) ? null : r.GetDateTime(26), r.IsDBNull(27) ? null : r.GetInt32(27));
    }

    private static async Task<IResult> ListAgentsAsync(
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, owner_user_id, name, system_prompt, step_limit, gender, background_after_seconds, subagent_number
            FROM agents
            WHERE owner_user_id = @owner_user_id
            ORDER BY name, id;
            """;

        var agents = new List<AgentResponse>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            agents.Add(ReadAgentResponse(reader));
        }

        return Results.Ok(agents);
    }

    private static async Task<IResult> CreateAgentAsync(
        CreateAgentRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || !TextBounds.IsPersistable(name) || name.Length > MaxAgentNameLength)
        {
            return Invalid($"Name must contain 1 to {MaxAgentNameLength} characters after trimming.");
        }

        if (request.SystemPrompt is null || !TextBounds.IsPersistable(request.SystemPrompt) || System.Text.Encoding.UTF8.GetByteCount(request.SystemPrompt) > MaxSystemPromptBytes)
        {
            return Invalid($"System prompt is required and must not exceed {MaxSystemPromptBytes} UTF-8 bytes ({MaxSystemPromptBytes / 1024} KiB).");
        }
        if (!RunStepLimit.IsValid(request.StepLimit))
            return Invalid(StepLimitError);
        if (!ForegroundCommands.IsValidAfterSeconds(request.BackgroundAfterSeconds))
            return Invalid(BackgroundAfterError);
        if (request.SubagentNumber is { } number && !SubagentNumber.IsValid(number))
            return Invalid(SubagentNumber.Error);
        if (!AgentGender.TryRead(request.Gender, out _, out var gender))
            return Invalid(AgentGender.Error);

        const string sql = """
            INSERT INTO agents (id, owner_user_id, name, system_prompt, step_limit, gender, background_after_seconds, subagent_number)
            VALUES (@id, @owner_user_id, @name, @system_prompt, @step_limit, @gender, @background_after, @subagent_number)
            RETURNING id, owner_user_id, name, system_prompt, step_limit, gender, background_after_seconds, subagent_number;
            """;

        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("system_prompt", request.SystemPrompt);
        command.Parameters.Add("step_limit", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            (object?)request.StepLimit ?? DBNull.Value;
        command.Parameters.Add("gender", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)gender ?? DBNull.Value;
        command.Parameters.Add("background_after", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            (object?)request.BackgroundAfterSeconds ?? DBNull.Value;
        command.Parameters.AddWithValue("subagent_number", (short)(request.SubagentNumber ?? SubagentNumber.Automatic));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        return Results.Json(ReadAgentResponse(reader), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAgentAsync(
        Guid agentId,
        CreateAgentRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        UserNotificationBroadcaster notificationBroadcaster,
        CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || !TextBounds.IsPersistable(name) || name.Length > MaxAgentNameLength)
        {
            return Invalid($"Name must contain 1 to {MaxAgentNameLength} characters after trimming.");
        }

        if (request.SystemPrompt is null || !TextBounds.IsPersistable(request.SystemPrompt) || System.Text.Encoding.UTF8.GetByteCount(request.SystemPrompt) > MaxSystemPromptBytes)
        {
            return Invalid($"System prompt is required and must not exceed {MaxSystemPromptBytes} UTF-8 bytes ({MaxSystemPromptBytes / 1024} KiB).");
        }
        if (!RunStepLimit.IsValid(request.StepLimit))
            return Invalid(StepLimitError);
        if (!ForegroundCommands.IsValidAfterSeconds(request.BackgroundAfterSeconds))
            return Invalid(BackgroundAfterError);
        if (request.SubagentNumber is { } number && !SubagentNumber.IsValid(number))
            return Invalid(SubagentNumber.Error);
        // An omitted gender stays as it is; null clears it.
        if (!AgentGender.TryRead(request.Gender, out var genderPresent, out var gender))
            return Invalid(AgentGender.Error);

        // The step limit is snapshotted onto each run at admission; changing it
        // affects later runs only and does not alter any provider continuation.
        // A native provider's session is given up only for another prompt: any other setting would have it read the whole context
        // again for nothing.
        const string sql = """
            WITH previous AS MATERIALIZED (
                SELECT id AS agent, system_prompt AS prompt FROM agents WHERE id = @id AND owner_user_id = @owner_user_id FOR UPDATE
            ), updated AS (
                UPDATE agents
                SET name = @name, system_prompt = @system_prompt, step_limit = @step_limit,
                    gender = CASE WHEN @gender_present THEN @gender ELSE gender END,
                    background_after_seconds = @background_after,
                    subagent_number = COALESCE(@subagent_number, subagent_number)
                FROM previous WHERE id = previous.agent
                RETURNING id, owner_user_id, name, system_prompt, step_limit, gender, background_after_seconds, subagent_number,
                    system_prompt IS DISTINCT FROM previous.prompt AS new_prompt
            ), reset_continuations AS (
                UPDATE execution_scopes c
                SET provider_continuation_id = NULL,
                    provider_continuation_fingerprint = NULL
                WHERE c.conversation_id IN (SELECT id FROM conversations WHERE agent_id=@id)
                  AND c.owner_user_id = @owner_user_id
                  AND EXISTS (SELECT 1 FROM updated WHERE new_prompt)
                  AND c.provider_continuation_id IS NOT NULL
            )
            SELECT id, owner_user_id, name, system_prompt, step_limit, gender, background_after_seconds, subagent_number FROM updated;
            """;

        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", agentId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("system_prompt", request.SystemPrompt);
        command.Parameters.Add("step_limit", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            (object?)request.StepLimit ?? DBNull.Value;
        command.Parameters.AddWithValue("gender_present", genderPresent);
        command.Parameters.Add("gender", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)gender ?? DBNull.Value;
        command.Parameters.Add("background_after", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            (object?)request.BackgroundAfterSeconds ?? DBNull.Value;
        // An omitted number stays as it is.
        command.Parameters.Add("subagent_number", NpgsqlTypes.NpgsqlDbType.Smallint).Value = (object?)(short?)request.SubagentNumber ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return ApiErrors.NotFound("agent");
        }

        var response = ReadAgentResponse(reader);
        await reader.DisposeAsync();
        await ownerDb.CommitAsync(cancellationToken);
        notificationBroadcaster.NotifyAttentionChanged(currentIdentity.User.Id);
        return Results.Ok(response);
    }

    internal const int MaxConversationSearchLength = 100;
    internal const int MaxConversationSearchResults = 50;

    internal sealed record ConversationSearchResult(
        Guid Id, Guid AgentId, string AgentName, string Title, Guid? ProjectId, DateTime? LastActivityAt, DateTime? CreatedAt);

    // GET /api/conversations/search?q=&limit=: the caller's conversations of every agent whose title, or whose agent's
    // name, has every typed word (TypedWords): those with them all in the title first, each group most
    // recently active first. The same conversations the web's list shows: no cron-job conversations and no subagent
    // children. No message text: an account has at most a few thousand conversations, which the owner index reads
    // directly; searching message text needs a text index of its own.
    private static async Task<IResult> SearchConversationsAsync(
        string? q, int? limit, IConfiguration configuration, CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var text = q?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxConversationSearchLength || !TextBounds.IsPersistable(text))
            return Results.BadRequest(new { error = $"q must contain 1 to {MaxConversationSearchLength} characters." });
        if (limit is < 1 or > MaxConversationSearchResults)
            return Results.BadRequest(new { error = $"limit must be between 1 and {MaxConversationSearchResults}." });
        const string sql = $"""
            SELECT c.id, c.agent_id, a.name, c.title, cc.project_id, activity.last_activity_at, c.created_at
            FROM conversations c
            INNER JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
            LEFT JOIN coding_conversations cc ON cc.conversation_id=c.id
            CROSS JOIN LATERAL (SELECT NOT EXISTS (SELECT 1 FROM unnest(@patterns) word
                WHERE c.title NOT ILIKE word ESCAPE '\') AS title) match
            LEFT JOIN LATERAL (SELECT {ConversationDirectory.LastActivitySql} AS last_activity_at) activity ON true
            WHERE c.owner_user_id=@owner
              AND (match.title OR NOT EXISTS (SELECT 1 FROM unnest(@patterns) word
                  WHERE c.title NOT ILIKE word ESCAPE '\' AND a.name NOT ILIKE word ESCAPE '\'))
              AND NOT EXISTS (SELECT 1 FROM cron_jobs j WHERE j.conversation_id=c.id)
              AND NOT EXISTS (SELECT 1 FROM team_members t WHERE t.conversation_id=c.id)
            ORDER BY match.title DESC, activity.last_activity_at DESC NULLS LAST, c.title, c.id
            LIMIT @limit;
            """;
        var results = new List<ConversationSearchResult>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        command.Parameters.AddWithValue("patterns", TypedWords.PatternsOf(text));
        command.Parameters.AddWithValue("limit", limit ?? 20);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                reader.IsDBNull(6) ? null : reader.GetDateTime(6)));
        return Results.Ok(results);
    }

    private static async Task<IResult> DeleteAgentAsync(
        Guid agentId, IConfiguration configuration, CurrentIdentity currentIdentity,
        ConversationDeletionSettlement deletion, CronJobStore cronJobStore,
        CronJobWakeSignal cronJobWakeSignal, UserNotificationBroadcaster notificationBroadcaster,
        CodingTerminalService terminals, CancellationToken cancellationToken)
    {
        IResult? refusal = null;
        var outcome = await deletion.ExecuteAgentAsync(currentIdentity.User.Id, agentId,
            async (_, commit, token) =>
            {
                refusal = await DeleteAgentPhaseAsync(agentId, configuration, currentIdentity, commit,
                    cronJobStore, token);
                // Project terminals close once the deletion is otherwise admitted; the commit
                // phase refuses a terminal opened meanwhile.
                if (refusal is null && !commit && !await terminals.CloseAgentAsync(currentIdentity.User.Id, agentId, token))
                    refusal = TerminalCleanupUnconfirmed();
                return refusal is null ? ConversationDeletionStatus.Confirmed : ConversationDeletionStatus.Conflict;
            }, cancellationToken);
        if (outcome != ConversationDeletionStatus.Confirmed) return refusal ?? DeletionFailure(outcome, "agent");
        cronJobWakeSignal.Signal();
        notificationBroadcaster.NotifyAttentionChanged(currentIdentity.User.Id);
        return Results.NoContent();
    }

    private static async Task<IResult?> DeleteAgentPhaseAsync(
        Guid agentId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        bool commitDeletion,
        CronJobStore cronJobStore,
        CancellationToken cancellationToken)
    {
        const string lockBindingsSql = "SELECT id FROM channel_bindings WHERE agent_id = @agent_id AND owner_user_id = @owner_user_id ORDER BY id FOR UPDATE";
        const string lockAgentSql = "SELECT 1 FROM agents WHERE id = @agent_id AND owner_user_id = @owner_user_id FOR UPDATE";
        const string lockConversationsSql = "SELECT id FROM conversations WHERE agent_id = @agent_id AND owner_user_id = @owner_user_id ORDER BY id FOR UPDATE";
        const string activeSql = """
            SELECT EXISTS (
                SELECT 1 FROM runs r
                JOIN conversations c ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
                WHERE c.agent_id = @agent_id AND c.owner_user_id = @owner_user_id
                  AND r.status IN ('queued', 'running')
                UNION ALL
                SELECT 1 FROM exec_jobs j
                WHERE j.agent_id = @agent_id AND j.owner_user_id = @owner_user_id
                  AND (j.status IN ('queued', 'running')
                       OR (j.started_at IS NOT NULL AND j.process_settled_at IS NULL))
                UNION ALL SELECT 1 FROM subagent_tasks t JOIN conversations c ON c.id=t.child_conversation_id
                WHERE c.agent_id=@agent_id AND c.owner_user_id=@owner_user_id AND t.settled_at IS NULL);
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await cronJobStore.LockScheduleForMutationAsync(ownerDb, cancellationToken);
        // Channel mutations lock a binding before its agent/conversation. Preserve that
        // order here so agent deletion cannot deadlock a concurrent rotation.
        await using (var command = new NpgsqlCommand(lockBindingsSql, connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        // The team locks of the agent's subagent teams before its rows (SubagentStore.LockTeamsAsync): the cascade deletes
        // their members, which the retirement sweep and the scheduler lock under the team lock.
        var teams = await SubagentStore.TeamsReachedAsync(connection, transaction, currentIdentity.User.Id, [], cancellationToken, agentId);
        await SubagentStore.LockTeamsAsync(connection, transaction, teams, cancellationToken);
        await using (var command = new NpgsqlCommand(lockAgentSql, connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if (await command.ExecuteScalarAsync(cancellationToken) is null) return ApiErrors.NotFound("agent");
        }
        var conversations = new List<Guid>();
        await using (var command = new NpgsqlCommand(lockConversationsSql, connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) conversations.Add(reader.GetGuid(0));
        }
        // A member created (by a run that ended) after the teams were read: its team lock would now come after rows.
        if ((await SubagentStore.TeamsReachedAsync(connection, transaction, currentIdentity.User.Id, [.. conversations], cancellationToken))
            .Except(teams).Any())
            return Results.Conflict(new { error = "The agent's subagent teams changed during deletion. Delete again." });
        await using (var command = new NpgsqlCommand(activeSql, connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
                return Results.Conflict(new { error = "Cannot delete an agent while a conversation has an active run or queued, running, or process-unsettled background exec job." });
        }
        if (commitDeletion)
        {
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM coding_terminals t JOIN conversations c ON c.id = t.conversation_id
                    WHERE t.owner_user_id = @owner_user_id AND (t.agent_id = @agent_id OR c.agent_id = @agent_id));
                """, connection, transaction);
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
                return Results.Conflict(new { error = "A project terminal of this agent was opened during deletion. Close it and delete again." });
        }
        if (!commitDeletion)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        await ChannelOutboxStore.LockConversationDeliveryAsync(connection, transaction, currentIdentity.User.Id, [.. conversations], cancellationToken);
        await ConversationWakeStore.LockConversationRunsAndWakesAsync(connection, transaction, currentIdentity.User.Id, [.. conversations], cancellationToken);
        await using (var command = new NpgsqlCommand("DELETE FROM agents WHERE id = @agent_id AND owner_user_id = @owner_user_id", connection, transaction))
        {
            command.Parameters.AddWithValue("agent_id", agentId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    private static async Task<IResult> CreateConversationAsync(
        Guid agentId,
        CreateConversationRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        ProviderPluginDescriptorCatalog providerPlugins,
        CancellationToken cancellationToken)
    {
        var title = request.Title?.Trim();
        if (string.IsNullOrEmpty(title) || !TextBounds.IsPersistable(title) || title.Length > MaxConversationTitleLength)
        {
            return Invalid($"Title must contain 1 to {MaxConversationTitleLength} characters after trimming.");
        }

        const string sql = """
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            SELECT @id, @owner_user_id, id, @title
            FROM agents
            WHERE id = @agent_id AND owner_user_id = @owner_user_id
            RETURNING id, owner_user_id, agent_id, title, provider_id,
                (SELECT name FROM providers WHERE providers.id=conversations.provider_id),
                selected_model, reasoning_effort, NULL::uuid, NULL::uuid, created_at;
            """;

        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        // The new conversation takes the person's own Chat preference: refused here, with the fix, when that provider
        // cannot serve it (its first turn would be refused otherwise). A disable that lands after this is told there.
        if (await RefusedConversationProvider.UnusablePersonalDefaultAsync(
                connection, ownerDb.Transaction, currentIdentity.User.Id, providerPlugins, cancellationToken) is { } unusable)
            return Results.Conflict(new { error = unusable, code = "default_provider_unusable" });
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("title", title);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return ApiErrors.NotFound("agent");
            }

            // The browser can select this ID from an authoritative directory read
            // even if the response body is interrupted after the creation headers.
            var created = ReadConversationResponse(reader) with { LastActivityAt = reader.GetDateTime(10), CreatedAt = reader.GetDateTime(10) };
            return Results.Created($"/api/conversations/{created.Id}", created);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.NotNullViolation && exception.ColumnName == "provider_id")
        {
            return NoChatProvider(currentIdentity.User);
        }
    }

    // No personal or instance default exists yet, as on a new installation (spec AC21). The person can act on this; a 500 says nothing.
    internal static IResult NoChatProvider(CurrentUser user) => Results.Conflict(new
    {
        error = user.Role == AccountRoles.Administrator
            ? "No provider is set up for new conversations yet. Add one under Settings → Connections (it is chosen for new conversations there), or sign in to a personal provider under Account."
            : "No provider is available to your account yet. Ask an Administrator to add one, or sign in to a personal provider under Account.",
        code = "no_chat_provider"
    });

    private static async Task<IResult> ListMessagesAsync(
        Guid conversationId,
        Guid? fromRunId,
        int? fromRunSequence,
        Guid? beforeRunId,
        int? beforeRunSequence,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        // A window's attachments are read once its messages are known: a later statement's snapshot could already see a
        // message the first did not.
        var window = new HistoryWindow(fromRunId, fromRunSequence, beforeRunId, beforeRunSequence);
        if (window.Error is { } invalidWindow) return Invalid(invalidWindow);
        var narrowed = window.Narrowed;
        var messagesSql = $"""
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            ){(narrowed ? HistoryWindow.CursorsExistSql : "")};

            SELECT m.id, m.conversation_id, m.run_id, m.run_sequence, m.role, {DeliveredMessages.OpeningContentSql("m")} AS content,
                   m.created_at, m.completion_tokens, NOT {TranscriptVisibility.MessageSql("m")}, NULL::text, NULL::integer
            FROM messages m
            INNER JOIN conversations c ON c.id = m.conversation_id
            WHERE m.conversation_id = @conversation_id AND c.owner_user_id = @owner_user_id
            {(narrowed ? $"AND m.id IN ({HistoryWindow.MessageIdsSql})" : "")}
            UNION ALL
            {DeliveredMessages.RowsSql}
            {(narrowed ? $"AND part.id IN ({HistoryWindow.DeliveredIdsSql})" : "")}
            ORDER BY created_at, id;
            """;
        var attachmentsSql = $"""
            SELECT attachment.message_id, attachment.id, attachment.original_file_name,
                   attachment.kind, attachment.media_type, attachment.byte_length,
                   encode(attachment.sha256, 'hex'), attachment.workspace_relative_path,
                   attachment.created_at, attachment.source_tool_execution_id
            FROM message_attachments attachment
            WHERE attachment.owner_user_id=@owner_user_id
              AND attachment.conversation_id=@conversation_id
              AND attachment.message_id IS NOT NULL
              {(narrowed ? "AND attachment.message_id = ANY(@page_ids)" : "")}
            ORDER BY attachment.message_id, attachment.ordinal;
            """;

        var messages = new List<MessageResponse>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(narrowed ? messagesSql : messagesSql + attachmentsSql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        if (narrowed) window.AddParameters(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0))
        {
            return ApiErrors.NotFound("conversation");
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(MessageResponse.Read(reader));
        }

        var ids = messages.Select(message => message.Id).ToArray();
        Dictionary<Guid, List<AttachmentMetadata>> attachments;
        if (narrowed)
        {
            await reader.DisposeAsync();
            await using var pageAttachments = new NpgsqlCommand(attachmentsSql, connection);
            pageAttachments.Parameters.AddWithValue("conversation_id", conversationId);
            pageAttachments.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            pageAttachments.Parameters.AddWithValue("page_ids", ids);
            await using var attachmentReader = await pageAttachments.ExecuteReaderAsync(cancellationToken);
            attachments = await AttachmentMetadata.ReadByMessageAsync(attachmentReader, cancellationToken);
        }
        else
        {
            await reader.NextResultAsync(cancellationToken);
            attachments = await AttachmentMetadata.ReadByMessageAsync(reader, cancellationToken);
            await reader.DisposeAsync();
        }
        var skills = await MessageSkillChips.ReadForMessagesAsync(connection, currentIdentity.User.Id, conversationId, ids, cancellationToken);

        return Results.Ok(messages.Select(message => message with
        {
            Attachments = attachments.GetValueOrDefault(message.Id) ?? [],
            Skills = skills?.GetValueOrDefault(message.Id)
        }));
    }

    /// <summary>Bound for one by-ID content read (reasoning text, tool output).</summary>
    private const int MaxContentReadIds = 32;

    /// <summary>
    /// The largest item budget of one history window (<c>GET …/history-window</c>, docs/api.md "History windows").
    /// </summary>
    internal const int MaxHistoryWindow = 500;

    /// <summary>
    /// Cursors that narrow the messages, reasoning, runs and tool lists to one window of the history, from the position
    /// <paramref name="FromRunId"/>/<paramref name="FromRunSequence"/> (inclusive) to
    /// <paramref name="BeforeRunId"/>/<paramref name="BeforeRunSequence"/> (exclusive); docs/api.md "History windows".
    /// Positions order a run's rows by (run created_at, run id, run_sequence), and a cursor without a sequence is its run's
    /// start. A run itself sits at its end, after its rows: a window that starts inside a run lists that run, one that ends
    /// inside it does not. A message without a run sits at its created_at after every run created then or earlier, so a
    /// window holds those created from its first cursor run's <c>created_at</c> to its second's. Consecutive windows
    /// therefore partition every list. Without either cursor a list is whole. A cursor names a run of the conversation, or
    /// the request is 404.
    /// </summary>
    private sealed record HistoryWindow(Guid? FromRunId, int? FromRunSequence, Guid? BeforeRunId, int? BeforeRunSequence)
    {
        internal bool Narrowed => FromRunId is not null || BeforeRunId is not null;

        /// <summary>Why the cursors are not a window, or null.</summary>
        internal string? Error =>
            FromRunSequence is not null && FromRunId is null ? "fromRunSequence needs fromRunId."
            : BeforeRunSequence is not null && BeforeRunId is null ? "beforeRunSequence needs beforeRunId."
            : FromRunSequence < 0 || BeforeRunSequence < 0 ? "A run sequence cursor must not be negative."
            : null;

        internal const string CursorsExistSql = """
             AND (@from_run_id::uuid IS NULL OR EXISTS (
                    SELECT 1 FROM runs cursor WHERE cursor.id = @from_run_id
                      AND cursor.conversation_id = @conversation_id AND cursor.owner_user_id = @owner_user_id))
             AND (@before_run_id::uuid IS NULL OR EXISTS (
                    SELECT 1 FROM runs cursor WHERE cursor.id = @before_run_id
                      AND cursor.conversation_id = @conversation_id AND cursor.owner_user_id = @owner_user_id))
            """;

        private static string Cursor(string parameter, string columns) => $"""
            (SELECT {columns} FROM runs cursor WHERE cursor.id = @{parameter}
                      AND cursor.conversation_id = @conversation_id AND cursor.owner_user_id = @owner_user_id)
            """;

        private static string FromSql(string run) =>
            $"(@from_run_id::uuid IS NULL OR ({run}.created_at, {run}.id) >= {Cursor("from_run_id", "cursor.created_at, cursor.id")})";

        /// <summary>The run <paramref name="run"/> (an alias of <c>runs</c>) is in the window: its end is.</summary>
        internal static string RunSql(string run) => $"""
            {FromSql(run)}
                  AND (@before_run_id::uuid IS NULL OR ({run}.created_at, {run}.id) < {Cursor("before_run_id", "cursor.created_at, cursor.id")})
            """;

        /// <summary>Rows of the run <paramref name="run"/> can be in the window: it is, or the window ends inside it.</summary>
        internal static string RowRunSql(string run) => $"""
            {FromSql(run)}
                  AND (@before_run_id::uuid IS NULL OR ({run}.created_at, {run}.id) < {Cursor("before_run_id", "cursor.created_at, cursor.id")}
                       OR @before_run_sequence::integer IS NOT NULL AND {run}.id = @before_run_id)
            """;

        /// <summary>
        /// The row <paramref name="row"/> of the run <paramref name="run"/> lies inside the window's sequence bounds, as an
        /// index range on (run_id, run_sequence). Sequences are never negative.
        /// </summary>
        internal static string SequenceSql(string run, string row) => $"""
            {row}.run_sequence >= CASE WHEN {run}.id = @from_run_id THEN coalesce(@from_run_sequence::integer, 0) ELSE 0 END
                      AND {row}.run_sequence <= CASE WHEN {run}.id = @before_run_id THEN @before_run_sequence::integer - 1 ELSE 2147483647 END
            """;

        /// <summary>
        /// The ids of the window's rows of <paramref name="table"/> (messages, reasoning_messages): the runs through their
        /// conversation order index, then each run's rows by its (run_id, run_sequence) index. A run's messages are its user
        /// message and its replies (the role check), each read through its own partial index.
        /// </summary>
        private static string RowIdsSql(string table, params string[] predicates) => $"""
            SELECT window_row.id FROM runs window_run
                    CROSS JOIN LATERAL ({string.Join(" UNION ALL ", predicates.Select(predicate => $"""
                        SELECT item.id FROM {table} item
                        WHERE item.run_id = window_run.id{predicate} AND {SequenceSql("window_run", "item")}
                        """))}) window_row
                    WHERE window_run.conversation_id = @conversation_id AND window_run.owner_user_id = @owner_user_id
                      AND {RowRunSql("window_run")}
            """;

        /// <summary>The window's delivered messages (<see cref="DeliveredMessages"/>), each at the sequence it followed.</summary>
        internal static string DeliveredIdsSql => $"""
            SELECT window_row.id FROM runs window_run
                    CROSS JOIN LATERAL (
                        SELECT item.id FROM (
                            SELECT appended.id, appended.after_sequence AS run_sequence
                            FROM messages input JOIN conversation_input_appends appended ON appended.message_id = input.id
                            WHERE input.run_id = window_run.id AND input.role = 'user') item
                        WHERE {SequenceSql("window_run", "item")}) window_row
                    WHERE window_run.conversation_id = @conversation_id AND window_run.owner_user_id = @owner_user_id
                      AND {RowRunSql("window_run")}
            """;

        internal static string ReasoningIdsSql => RowIdsSql("reasoning_messages", "");

        // Messages without a run through the conversation's (created_at, id) index.
        internal static string MessageIdsSql => $"""
            {RowIdsSql("messages", " AND item.role = 'user'", " AND item.role = 'assistant'")}
                    UNION ALL
                    SELECT window_message.id FROM messages window_message
                    WHERE window_message.conversation_id = @conversation_id AND window_message.owner_user_id = @owner_user_id
                      AND window_message.run_id IS NULL
                      AND (@from_run_id::uuid IS NULL OR window_message.created_at >= {Cursor("from_run_id", "cursor.created_at")})
                      AND (@before_run_id::uuid IS NULL OR window_message.created_at < {Cursor("before_run_id", "cursor.created_at")})
            """;

        internal void AddParameters(NpgsqlCommand command)
        {
            command.Parameters.Add("from_run_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)FromRunId ?? DBNull.Value;
            command.Parameters.Add("from_run_sequence", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)FromRunSequence ?? DBNull.Value;
            command.Parameters.Add("before_run_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)BeforeRunId ?? DBNull.Value;
            command.Parameters.Add("before_run_sequence", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)BeforeRunSequence ?? DBNull.Value;
        }
    }

    /// <summary>
    /// Where the newest window of at most <paramref name="limit"/> items (messages and tool rows) before the optional cursor
    /// <paramref name="beforeRunId"/>/<paramref name="beforeRunSequence"/> starts: <c>{ fromRunId, fromRunSequence }</c>.
    /// Whole runs while they fit: the oldest run whose rows, every newer run's (up to the cursor) and the messages without
    /// a run in that time fit. When the newest run (or the part of it before the cursor) alone does not fit, the window
    /// starts inside it, at the oldest provider turn from which it fits (<see cref="HistoryWindowCutAsync"/>), and holds at
    /// least that run's newest turn. <c>fromRunSequence</c> is null at a run's start; <c>fromRunId</c> is null when the
    /// window reaches the conversation's first run, so it is the rest of the history (with any messages without a run older
    /// than that run). Counting stops after <c>limit + 1</c> runs, and after <c>limit + 1</c> replies and tool calls of a run.
    /// </summary>
    private static async Task<IResult> HistoryWindowAsync(
        Guid conversationId,
        int? limit,
        Guid? beforeRunId,
        int? beforeRunSequence,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (limit is not (>= 1 and <= MaxHistoryWindow)) return Invalid($"limit must be from 1 to {MaxHistoryWindow}.");
        var window = new HistoryWindow(null, null, beforeRunId, beforeRunSequence);
        if (window.Error is { } invalid) return Invalid(invalid);
        var sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            ){HistoryWindow.CursorsExistSql};

            -- A run's items are counted up to limit + 1 of each kind: past the budget only "more" matters.
            WITH candidate AS MATERIALIZED (
                SELECT run.id, run.created_at,
                       (SELECT count(*) FROM messages message WHERE message.run_id = run.id AND message.role = 'user'
                            AND {HistoryWindow.SequenceSql("run", "message")})
                       + (SELECT count(*) FROM (SELECT FROM messages message WHERE message.run_id = run.id
                            AND message.role = 'assistant' AND {HistoryWindow.SequenceSql("run", "message")} LIMIT @runs) replies)
                       + (SELECT count(*) FROM (SELECT FROM tool_executions tool WHERE tool.run_id = run.id
                            AND {HistoryWindow.SequenceSql("run", "tool")} LIMIT @runs) calls) AS items
                FROM runs run
                WHERE run.conversation_id = @conversation_id AND run.owner_user_id = @owner_user_id AND {HistoryWindow.RowRunSql("run")}
                ORDER BY run.created_at DESC, run.id DESC
                LIMIT @runs),
            -- Messages without a run join the window of the runs around their time, so they count against it too.
            loose AS MATERIALIZED (
                SELECT message.created_at FROM messages message
                WHERE message.conversation_id = @conversation_id AND message.owner_user_id = @owner_user_id
                  AND message.run_id IS NULL AND message.created_at >= (SELECT min(created_at) FROM candidate)
                  AND (@before_run_id::uuid IS NULL OR message.created_at < (SELECT cursor.created_at FROM runs cursor
                      WHERE cursor.id = @before_run_id AND cursor.conversation_id = @conversation_id
                        AND cursor.owner_user_id = @owner_user_id)))
            SELECT candidate.id, candidate.items, (SELECT count(*) FROM loose WHERE loose.created_at >= candidate.created_at)
            FROM candidate
            ORDER BY candidate.created_at DESC, candidate.id DESC;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        Guid? from = null;
        Guid split;
        long budget;
        bool older;
        await using (var command = new NpgsqlCommand(sql, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            command.Parameters.AddWithValue("runs", limit.Value + 1);
            window.AddParameters(command);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
            await reader.NextResultAsync(cancellationToken);
            long items = 0;
            var runs = 0;
            while (true)
            {
                if (!await reader.ReadAsync(cancellationToken))
                    // Every run up to the cursor fit: the window reaches the start unless counting stopped early.
                    return Results.Ok(new HistoryWindowStart(runs > limit ? from : null, null));
                runs++;
                items += reader.GetInt64(1);
                if (items + reader.GetInt64(2) > limit) break;
                from = reader.GetGuid(0);
            }
            if (from is not null) return Results.Ok(new HistoryWindowStart(from, null));
            split = reader.GetGuid(0);
            budget = limit.Value - reader.GetInt64(2);
            older = await reader.ReadAsync(cancellationToken);
        }
        var cut = await HistoryWindowCutAsync(ownerDb.Connection, split, split == beforeRunId ? beforeRunSequence : null,
            budget, limit.Value, cancellationToken);
        // The first run's start is the start of the history.
        return Results.Ok(cut is null && !older ? new HistoryWindowStart(null, null) : new HistoryWindowStart(split, cut));
    }

    private sealed record HistoryWindowStart(Guid? FromRunId, int? FromRunSequence);

    /// <summary>
    /// One window of the history in one answer, so that opening a conversation costs the browser one round trip: the start
    /// that <see cref="HistoryWindowAsync"/> gives for <paramref name="limit"/>, or the given one, and the four lists narrowed
    /// to it as each list's own route narrows them (reasoning without text, tool output sizes for older rows).
    /// </summary>
    private static async Task<IResult> HistoryAsync(
        Guid conversationId,
        int? limit,
        Guid? fromRunId,
        int? fromRunSequence,
        Guid? beforeRunId,
        int? beforeRunSequence,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        RunExecutionSettlement settlement,
        AssistantDeltaBroadcaster deltaBroadcaster,
        CancellationToken cancellationToken)
    {
        // Before the first read: what is notified from here on may be missing in this answer (ConversationEvents).
        var version = deltaBroadcaster.ReadVersion();
        var start = new HistoryWindowStart(fromRunId, fromRunSequence);
        if (limit is not null)
        {
            if (fromRunId is not null || fromRunSequence is not null) return Invalid("limit and fromRunId cannot be combined.");
            var window = await HistoryWindowAsync(
                conversationId, limit, beforeRunId, beforeRunSequence, configuration, currentIdentity, cancellationToken);
            if (window is not Ok<HistoryWindowStart> { Value: { } newest }) return window;
            start = newest;
        }
        var (from, sequence) = start;
        var messages = ListMessagesAsync(
            conversationId, from, sequence, beforeRunId, beforeRunSequence, configuration, currentIdentity, cancellationToken);
        var reasoning = ListReasoningMessagesAsync(
            conversationId, "false", from, sequence, beforeRunId, beforeRunSequence, configuration, currentIdentity, cancellationToken);
        var runs = ListRunsAsync(
            conversationId, from, sequence, beforeRunId, beforeRunSequence, configuration, currentIdentity, settlement, cancellationToken);
        var tools = ListConversationToolExecutionsAsync(
            conversationId, "false", from, sequence, beforeRunId, beforeRunSequence, configuration, currentIdentity, cancellationToken);
        var lists = await Task.WhenAll(messages, reasoning, runs, tools);
        // A list refuses as its own route does (an unknown conversation or cursor); the refusals are the same for all four.
        if (lists.FirstOrDefault(list => list is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK }) is { } refusal) return refusal;
        object? Rows(int index) => ((IValueHttpResult)lists[index]).Value;
        return Results.Ok(new
        {
            version,
            start.FromRunId,
            start.FromRunSequence,
            messages = Rows(0),
            reasoningMessages = Rows(1),
            runs = Rows(2),
            toolExecutions = Rows(3)
        });
    }

    /// <summary>
    /// Where a window of at most <paramref name="budget"/> messages and tool rows starts inside the run
    /// <paramref name="runId"/>, among its rows before the sequence <paramref name="below"/> (all of them when null): the
    /// oldest provider turn from which the rows fit, or the newest turn when none does. Null is the run's start. A turn starts
    /// at any row except reasoning's next row, a reply's tool call and a tool call of the same provider turn as the one
    /// before (historyWindow.ts <c>historyCutLinked</c>); rows sharing a sequence stay together. At most
    /// <c>4 × (limit + 2)</c> rows are read; a turn that has not ended by then starts the window at the run's start.
    /// </summary>
    private static async Task<int?> HistoryWindowCutAsync(NpgsqlConnection connection, Guid runId, int? below, long budget,
        int limit, CancellationToken cancellationToken)
    {
        // Kinds: 0 user message, 1 reply, 2 tool call, 3 reasoning; at one sequence they sort as the transcript does
        // (messages, tool calls, reasoning). Each kind reads only its newest rows, backwards through its (run_id,
        // run_sequence) index.
        const string sql = """
            SELECT run_sequence, kind, provider_turn_id FROM (
                (SELECT run_sequence, 0 AS kind, NULL::uuid AS provider_turn_id FROM messages
                 WHERE run_id = @run_id AND role = 'user' AND run_sequence < @below)
                UNION ALL
                (SELECT run_sequence, 1, NULL FROM messages WHERE run_id = @run_id AND role = 'assistant' AND run_sequence < @below
                 ORDER BY run_sequence DESC LIMIT @rows)
                UNION ALL
                (SELECT run_sequence, 2, provider_turn_id FROM tool_executions WHERE run_id = @run_id AND run_sequence < @below
                 ORDER BY run_sequence DESC LIMIT @rows)
                UNION ALL
                (SELECT run_sequence, 3, NULL FROM reasoning_messages WHERE run_id = @run_id AND run_sequence < @below
                 ORDER BY run_sequence DESC LIMIT @rows)) item
            ORDER BY run_sequence DESC, kind DESC
            LIMIT @rows;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("below", below ?? int.MaxValue);
        var rows = 4 * (limit + 2);
        command.Parameters.AddWithValue("rows", rows);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        int? cut = null;
        (int Sequence, int Kind, Guid? Turn)? next = null;
        long items = 0;
        var read = 0;
        // Rows newest first: the row read last starts its sequence's group, and the row read after it ends the group before.
        while (true)
        {
            (int Sequence, int Kind, Guid? Turn)? row = await reader.ReadAsync(cancellationToken)
                ? (reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetGuid(2))
                : null;
            if (row is not null) read++;
            if (next is { } start && (row is null || row.Value.Sequence != start.Sequence))
            {
                if (row is null && read == rows) return cut;
                var starts = row is null || !HistoryCutLinked(row.Value.Kind, row.Value.Turn, start.Kind, start.Turn);
                if (starts)
                {
                    var at = row is null ? (int?)null : start.Sequence;
                    if (items > budget) return cut ?? at;
                    cut = at;
                }
            }
            if (row is null) return cut;
            if (row.Value.Kind != 3) items++;
            next = row;
        }
    }

    // A window never starts between reasoning and what follows it, a reply and its tool calls, or two tool calls of one
    // provider turn (historyWindow.ts historyCutLinked).
    private static bool HistoryCutLinked(int previousKind, Guid? previousTurn, int kind, Guid? turn) =>
        previousKind == 3 || previousKind == 1 && kind == 2 || previousKind == 2 && kind == 2 && turn is not null && turn == previousTurn;

    /// <summary>An optional <c>true</c>/<c>false</c> query flag; absent means <c>true</c>.</summary>
    internal static bool TryParseIncludeFlag(string? value, out bool include)
    {
        include = value is null or "true";
        return value is null or "true" or "false";
    }

    /// <summary>
    /// The conversation's reasoning rows in (created_at, id) order. <c>includeContent</c> is
    /// <c>true</c> (the default) or <c>false</c>; without content each row carries
    /// <c>contentBytes</c>, the UTF-8 octet count of its text, read from the stored value's
    /// length (<c>octet_length</c> in the UTF-8 database, the measure the schema bound uses)
    /// without reading the text itself. Rows are insert-only, so a row's content never changes.
    /// </summary>
    private static async Task<IResult> ListReasoningMessagesAsync(
        Guid conversationId,
        string? includeContent,
        Guid? fromRunId,
        int? fromRunSequence,
        Guid? beforeRunId,
        int? beforeRunSequence,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (!TryParseIncludeFlag(includeContent, out var withContent))
            return Invalid("includeContent must be true or false.");
        var window = new HistoryWindow(fromRunId, fromRunSequence, beforeRunId, beforeRunSequence);
        if (window.Error is { } invalidWindow) return Invalid(invalidWindow);
        var sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            ){(window.Narrowed ? HistoryWindow.CursorsExistSql : "")};

            SELECT id, conversation_id, run_id, run_sequence,
                   {(withContent ? "content" : "octet_length(content)")}, created_at,
                   NOT {TranscriptVisibility.ToolSql("reasoning_messages")}
            FROM reasoning_messages
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
            {(window.Narrowed ? $"AND id IN ({HistoryWindow.ReasoningIdsSql})" : "")}
            ORDER BY created_at, id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        if (window.Narrowed) window.AddParameters(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
        await reader.NextResultAsync(cancellationToken);
        if (withContent)
        {
            var messages = new List<ReasoningMessageResponse>();
            while (await reader.ReadAsync(cancellationToken))
                messages.Add(ReasoningMessageResponse.Read(reader));
            return Results.Ok(messages);
        }
        var metadata = new List<ReasoningMessageMetadataResponse>();
        while (await reader.ReadAsync(cancellationToken))
            metadata.Add(ReasoningMessageMetadataResponse.Read(reader));
        return Results.Ok(metadata);
    }

    /// <summary>
    /// Content of up to <see cref="MaxContentReadIds"/> reasoning rows of one owned
    /// conversation, as <c>[{ id, content }]</c> in (created_at, id) order. <c>ids</c> is a
    /// comma-separated list of 1..32 distinct hyphenated UUIDs (duplicates collapse). IDs that
    /// name no row of this conversation and owner are absent from the result, never an error.
    /// </summary>
    private static async Task<IResult> ListReasoningContentAsync(
        Guid conversationId,
        string? ids,
        HttpResponse response,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryParseContentIds(ids, out var requested))
            return Invalid($"ids must list 1 to {MaxContentReadIds} reasoning message UUIDs separated by commas.");
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            );

            SELECT id, content
            FROM reasoning_messages
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
              AND id = ANY(@ids)
            ORDER BY created_at, id;
            """;
        var contents = new List<ReasoningContentResponse>(requested.Length);
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("ids", requested);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            contents.Add(new ReasoningContentResponse(reader.GetGuid(0), reader.GetString(1)));
        return Results.Ok(contents);
    }

    private static bool TryParseContentIds(string? value, out Guid[] ids)
    {
        ids = [];
        if (string.IsNullOrEmpty(value)) return false;
        var distinct = new HashSet<Guid>();
        foreach (var range in value.AsSpan().Split(','))
        {
            // Exactly the 36-character hyphenated form: Guid parsing would also trim whitespace.
            var part = value.AsSpan(range);
            if (part.Length != 36 || !Guid.TryParseExact(part, "D", out var id)) return false;
            if (distinct.Add(id) && distinct.Count > MaxContentReadIds) return false;
        }
        ids = [.. distinct];
        return true;
    }

    private const string CompactionCursorSql = """
        SELECT created_at, id FROM conversation_compactions
        WHERE id=@before_id AND conversation_id=@conversation_id AND owner_user_id=@owner_user_id
        UNION ALL SELECT provider_pair_summarized_at, id FROM tool_executions
        WHERE id=@before_id AND conversation_id=@conversation_id AND owner_user_id=@owner_user_id AND provider_pair_summarized_at IS NOT NULL
        """;

    private const string ActiveCompactionFirst = "NOT @history AND NOT @succeeded_only AND @before_id IS NULL";

    internal static readonly string CompactionPageSql = $"""
        SELECT cc.*
        FROM (
            SELECT compaction.* FROM ({ConversationCompactionResponse.RowsSql("@limit",
                filter: $"(NOT @succeeded_only OR cc.status='succeeded') AND (@before_id IS NULL OR (cc.created_at, cc.id) < ({CompactionCursorSql}))",
                order: $"({ActiveCompactionFirst} AND {ConversationCompactionResponse.ActiveSql}) DESC",
                until: $"COALESCE((SELECT cursor.created_at FROM ({CompactionCursorSql}) cursor), 'infinity')")}) compaction
            ORDER BY ({ActiveCompactionFirst} AND compaction.active) DESC, compaction.created_at DESC, compaction.id DESC
            LIMIT @limit
        ) cc
        ORDER BY cc.created_at, cc.id;
        """;

    private static async Task<IResult> ListCompactionsAsync(
        Guid conversationId,
        Guid? beforeId,
        bool? history,
        bool? succeededOnly,
        int? limit,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 50) return Invalid("Compaction page limit must be from 1 to 50.");
        var sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            ) AND (@before_id IS NULL OR EXISTS (SELECT 1 FROM ({CompactionCursorSql}) cursor));

            {CompactionPageSql}
            """;
        var compactions = new List<ConversationCompactionResponse>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("history", history == true);
        command.Parameters.AddWithValue("succeeded_only", succeededOnly == true);
        command.Parameters.AddWithValue("limit", limit ?? 50);
        command.Parameters.Add("before_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)beforeId ?? DBNull.Value;
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            compactions.Add(ConversationCompactionResponse.Read(reader));
        return Results.Ok(compactions);
    }

    /// <summary>The text of one summary that a compaction list names, as the agent works with it: the archive and recent summaries
    /// of the conversation, or the summaries of the tool results that one maintenance pass shortened.</summary>
    private static async Task<IResult> GetCompactionAsync(Guid conversationId, Guid compactionId, IConfiguration configuration,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT content, recent_content FROM conversation_compactions
            WHERE id=@id AND conversation_id=@conversation_id AND owner_user_id=@owner_user_id AND status='succeeded';

            SELECT tool.id, tool.provider_tool_name, tool.provider_pair_summary
            FROM tool_executions tool JOIN tool_executions named ON named.id=@id AND named.conversation_id=tool.conversation_id
                AND named.owner_user_id=tool.owner_user_id AND named.provider_pair_summarized_at=tool.provider_pair_summarized_at
            WHERE tool.conversation_id=@conversation_id AND tool.owner_user_id=@owner_user_id AND tool.provider_pair_summarized_at IS NOT NULL
            ORDER BY tool.requested_at, tool.id;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", compactionId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
            return Results.Ok(new CompactionTextResponse(compactionId, reader.GetString(0), reader.GetString(1), []));
        await reader.NextResultAsync(cancellationToken);
        var tools = new List<ToolResultSummary>();
        while (await reader.ReadAsync(cancellationToken))
            tools.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        return tools.Count == 0 ? ApiErrors.NotFound("compaction") : Results.Ok(new CompactionTextResponse(compactionId, "", "", tools));
    }

    private static async Task<IResult> CompactOrdinaryConversationAsync(
        Guid conversationId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        ManualConversationCompactionService manualCompaction,
        CancellationToken cancellationToken)
    {
        return await ManualCompactionStart.StartAsync(
                configuration.GetConnectionString("Postgres")!, manualCompaction,
                currentIdentity.User.Id, conversationId, cancellationToken) switch
        {
            ManualCompactionStartStatus.NotFound => ApiErrors.NotFound("conversation"),
            ManualCompactionStartStatus.ProviderDisabled =>
                Results.Conflict(new { error = "The conversation provider is disabled." }),
            ManualCompactionStartStatus.Busy =>
                Results.Conflict(new { error = "Conversation has queued or running work." }),
            ManualCompactionStartStatus.Pending =>
                Results.Conflict(new { error = "Conversation compaction is already in progress." }),
            ManualCompactionStartStatus.Duplicate =>
                Results.Conflict(new { error = "Conversation compaction is already admitted." }),
            ManualCompactionStartStatus.Capacity => Results.Json(
                new { error = "Manual compaction capacity is occupied; no preparation was started." },
                statusCode: StatusCodes.Status503ServiceUnavailable),
            ManualCompactionStartStatus.Stopping => Results.Json(
                new { error = "Manual compaction is stopping; no preparation was started." },
                statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.Accepted($"/api/conversations/{conversationId:D}/compactions",
                new ConversationCompactionOutcome("pending",
                    "Conversation compaction is running in the background."))
        };
    }

    // A reset retains the auditable transcript but advances the ordinary scope to
    // an empty compaction boundary. The next turn therefore starts with only the
    // agent instruction (plus that new user message), without creating a second
    // conversation or deleting any durable evidence.
    private static async Task<IResult> ResetConversationContextAsync(
        Guid conversationId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        AssistantDeltaBroadcaster deltaBroadcaster,
        UserNotificationBroadcaster notificationBroadcaster,
        IPendingConversationRewindSource pendingRewinds,
        CancellationToken cancellationToken)
    {
        var load = $"""
            SELECT scope.id, scope.active_compaction_id,
                   p.id, p.name, p.type, p.base_url, c.selected_model,
                   p.request_timeout_seconds, p.configuration::text,
                   EXISTS (SELECT 1 FROM runs WHERE conversation_id=c.id
                       AND owner_user_id=c.owner_user_id AND status IN ('queued','running')),
                   EXISTS (SELECT 1 FROM conversation_compactions WHERE conversation_id=c.id
                       AND owner_user_id=c.owner_user_id AND status='pending'),
                   (SELECT m.id FROM messages m WHERE m.conversation_id=c.id
                       AND m.owner_user_id=c.owner_user_id AND {TranscriptVisibility.MessageSql("m")}
                       ORDER BY m.created_at DESC, m.id DESC LIMIT 1),
                   (SELECT m.run_id FROM messages m WHERE m.conversation_id=c.id
                       AND m.owner_user_id=c.owner_user_id AND {TranscriptVisibility.MessageSql("m")}
                       ORDER BY m.created_at DESC, m.id DESC LIMIT 1),
                   EXISTS (SELECT 1 FROM exec_jobs WHERE conversation_id=c.id
                       AND owner_user_id=c.owner_user_id AND (status IN ('queued','running')
                           OR (started_at IS NOT NULL AND process_settled_at IS NULL)))
            FROM conversations c
            INNER JOIN execution_scopes scope ON scope.conversation_id=c.id
                AND scope.owner_user_id=c.owner_user_id AND scope.kind='ordinary'
            INNER JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE c.id=@conversation AND c.owner_user_id=@owner
            FOR UPDATE OF c, scope, p;
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using var read = new NpgsqlCommand(load, connection, transaction);
        read.Parameters.AddWithValue("conversation", conversationId);
        read.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("conversation");
        if (reader.GetBoolean(9)) return Results.Conflict(new { error = "Conversation has queued or running work." });
        if (reader.GetBoolean(13)) return Results.Conflict(new
        {
            error = "A background command of this conversation is still running. Wait for it to end or cancel it under Background jobs, then clear the context."
        });
        if (reader.GetBoolean(10)) return Results.Conflict(new { error = "Conversation compaction is already in progress." });
        if (reader.IsDBNull(11)) return Results.Ok(new { status = "not_needed" });

        var scopeId = reader.GetGuid(0);
        var parentId = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
        var providerId = reader.GetGuid(2);
        var providerName = reader.GetString(3);
        var providerType = reader.GetString(4);
        var providerBaseUrl = reader.IsDBNull(5) ? null : reader.GetString(5);
        var model = reader.GetString(6);
        var timeout = reader.GetInt32(7);
        var providerConfiguration = reader.IsDBNull(8) ? "{}" : reader.GetString(8);
        var lastMessageId = reader.GetGuid(11);
        var lastRunId = reader.IsDBNull(12) ? (Guid?)null : reader.GetGuid(12);
        await reader.DisposeAsync();
        // A pending rewind hides history only at the next turn; a reset cut at its
        // still-visible tail would be rolled back by that same turn.
        if (await pendingRewinds.HoldsGitOperationAsync(connection, transaction, conversationId, cancellationToken)
            || await pendingRewinds.FindPendingAsync(connection, transaction, conversationId, cancellationToken) is not null)
            return Results.Conflict(new
            {
                error = "A rewind is pending. Send the next message or redo the rewind before clearing context.",
                code = "conversation_rewind_pending"
            });

        var resetId = Guid.NewGuid();
        const string save = """
            INSERT INTO conversation_compactions (
                id, owner_user_id, conversation_id, parent_compaction_id, trigger_run_id,
                is_context_reset,
                status, cutoff_kind, cutoff_source_id, cutoff_created_at,
                source_unit_count, source_rendered_tokens, source_digest,
                output_rendered_tokens, model, content, recent_content, completed_at,
                provider_id, provider_name, provider_type, provider_base_url,
                provider_model, provider_configuration, provider_request_timeout_seconds)
            VALUES (
                @id, @owner, @conversation, @parent, NULL, TRUE,
                'succeeded', @cutoff_kind, @cutoff_source_id, clock_timestamp(),
                1, 0, @digest,
                0, @model, '', '', clock_timestamp(),
                @provider_id, @provider_name, @provider_type, @provider_base_url,
                @provider_model, @provider_configuration::jsonb, @provider_timeout);

            """;
        await using var saveCommand = new NpgsqlCommand(save, connection, transaction);
        saveCommand.Parameters.AddWithValue("id", resetId);
        saveCommand.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        saveCommand.Parameters.AddWithValue("conversation", conversationId);
        saveCommand.Parameters.Add("parent", NpgsqlDbType.Uuid).Value = (object?)parentId ?? DBNull.Value;
        saveCommand.Parameters.AddWithValue("cutoff_kind", lastRunId is null ? ConversationCompactionProjection.OrdinaryTurnKind : ConversationCompactionProjection.RunKind);
        saveCommand.Parameters.AddWithValue("cutoff_source_id", lastRunId ?? lastMessageId);
        // This is a boundary receipt rather than a generated summary, but it
        // still needs a stable source identity for audit and chain validation.
        var resetDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"context-reset:{conversationId:D}:{lastMessageId:D}:{lastRunId?.ToString("D") ?? "ordinary"}")))
            .ToLowerInvariant();
        saveCommand.Parameters.AddWithValue("digest", resetDigest);
        saveCommand.Parameters.AddWithValue("model", model);
        saveCommand.Parameters.AddWithValue("provider_id", providerId);
        saveCommand.Parameters.AddWithValue("provider_name", providerName);
        saveCommand.Parameters.AddWithValue("provider_type", providerType);
        saveCommand.Parameters.AddWithValue("provider_base_url", (object?)providerBaseUrl ?? DBNull.Value);
        saveCommand.Parameters.AddWithValue("provider_model", model);
        saveCommand.Parameters.Add(new NpgsqlParameter("provider_configuration", NpgsqlDbType.Jsonb) { Value = providerConfiguration });
        saveCommand.Parameters.AddWithValue("provider_timeout", timeout);
        if (await saveCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Conversation context changed while it was being cleared.");

        const string advance = """
            UPDATE execution_scopes
            SET active_compaction_id=@id,
                provider_continuation_id=NULL,
                provider_continuation_fingerprint=NULL,
                context_reset_at=clock_timestamp(),
                evidence_epoch=evidence_epoch+1
            WHERE id=@scope AND owner_user_id=@owner AND conversation_id=@conversation
              AND active_compaction_id IS NOT DISTINCT FROM @parent
            RETURNING id;
            """;
        await using (var advanceCommand = new NpgsqlCommand(advance, connection, transaction))
        {
            advanceCommand.Parameters.AddWithValue("id", resetId);
            advanceCommand.Parameters.AddWithValue("scope", scopeId);
            advanceCommand.Parameters.AddWithValue("owner", currentIdentity.User.Id);
            advanceCommand.Parameters.AddWithValue("conversation", conversationId);
            advanceCommand.Parameters.Add("parent", NpgsqlDbType.Uuid).Value = (object?)parentId ?? DBNull.Value;
            if (await advanceCommand.ExecuteScalarAsync(cancellationToken) is not Guid)
                throw new InvalidOperationException("Conversation context changed while it was being cleared.");
        }
        // The agent no longer knows what it asked in this context, so nothing could use the answer.
        var endedQuestions = await PendingUserQuestionStore.ClearAsync(connection, transaction, currentIdentity.User.Id, conversationId,
            null, cancellationToken, scopeId);
        await transaction.CommitAsync(cancellationToken);
        deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        if (endedQuestions) notificationBroadcaster.NotifyAttentionChanged(currentIdentity.User.Id);
        return Results.Ok(new { status = "cleared", contextResetId = resetId });
    }

    private static async Task<IResult> EstimateContextAsync(
        Guid conversationId,
        ContextEstimateRequest request,
        CurrentIdentity currentIdentity,
        ConversationContextService contextService,
        CancellationToken cancellationToken)
    {
        if (request.CandidateMessage is not null
            && (string.IsNullOrWhiteSpace(request.CandidateMessage)
                || !TextBounds.IsPersistable(request.CandidateMessage) || request.CandidateMessage.Length > MaxMessageLength))
        {
            return Invalid(
                $"Candidate message must contain 1 to {MaxMessageLength} characters when provided.");
        }

        try
        {
            var estimate = await contextService.EstimateAsync(
                conversationId,
                currentIdentity.User.Id,
                request.CandidateMessage,
                cancellationToken, request.ResumeRunId);
            return estimate is null ? ApiErrors.NotFound("conversation") : Results.Ok(estimate);
        }
        catch (Exception exception) when (
            exception is ProviderContextUnavailableException
                or ProviderUnavailableException
                or ProviderProtocolException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Results.Json(
                new
                {
                    error = exception is ProviderContextDiagnosticException diagnostic
                    ? diagnostic.Message
                    : "Provider context metadata or exact prompt counting is unavailable."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> UpdateConversationAsync(
        Guid conversationId,
        CreateConversationRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        AssistantDeltaBroadcaster deltaBroadcaster,
        UserNotificationBroadcaster notificationBroadcaster,
        CancellationToken cancellationToken)
    {
        var title = request.Title?.Trim();
        if (string.IsNullOrEmpty(title) || !TextBounds.IsPersistable(title) || title.Length > MaxConversationTitleLength)
        {
            return Invalid($"Title must contain 1 to {MaxConversationTitleLength} characters after trimming.");
        }

        var sql = $"""
            UPDATE conversations
            SET title = @title
            WHERE id = @id AND owner_user_id = @owner_user_id
            RETURNING id, owner_user_id, agent_id, title, provider_id,
                (SELECT name FROM providers WHERE providers.id=conversations.provider_id),
                selected_model, reasoning_effort,
                (SELECT cc.project_id FROM coding_conversations cc WHERE cc.conversation_id = conversations.id),
                (SELECT t.parent_conversation_id FROM team_members t WHERE t.conversation_id = conversations.id),
                (SELECT {ChannelChatterEndpoints.ChatterConversationSql} FROM conversations c WHERE c.id = conversations.id),
                {ConversationOrigin.ColumnsSql("conversations")};
            """;

        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("title", title);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return ApiErrors.NotFound("conversation");
        }

        var response = ReadConversationResponse(reader) with { ChannelChatter = reader.GetBoolean(10), BranchedFrom = ConversationOrigin.Read(reader, 11) };
        await reader.DisposeAsync();
        await ownerDb.CommitAsync(cancellationToken);
        deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        notificationBroadcaster.NotifyAttentionChanged(currentIdentity.User.Id);
        return Results.Ok(response);
    }

    private static async Task<IResult> DeleteConversationAsync(
        Guid conversationId, IConfiguration configuration, CurrentIdentity currentIdentity,
        ConversationDeletionSettlement deletion, AssistantDeltaBroadcaster deltaBroadcaster,
        UserNotificationBroadcaster notificationBroadcaster, CodingTerminalService terminals,
        ConversationTurnQueueService turnQueue, RunCancellationCoordinator cancellationCoordinator,
        CancellationToken cancellationToken, bool discardQueue = false)
    {
        // Stop alone cannot make a conversation with queued messages idle (the next one follows the stopped run), so
        // its deletion stops the run itself. All or nothing for the person: every refusal that stopping the run cannot
        // lift is found first, with nothing changed; then the run is stopped and its queue kept, unsent; and only the
        // deletion's own commit discards the queue, with the conversation. When the deletion is refused after the stop
        // (the stopped run's cleanup is not confirmed yet), the queue is still there, held, and the same request
        // finishes the deletion.
        var stoppedForDeletion = false;
        if (discardQueue)
        {
            if (await DeleteConversationPhaseAsync(conversationId, configuration, currentIdentity, deletion, null,
                    DeletionPhase.BeforeStop, cancellationToken) is { } early)
                return early;
            stoppedForDeletion = await turnQueue.StopAndHoldAsync(currentIdentity.User.Id, conversationId, cancellationCoordinator, cancellationToken);
        }
        IResult? refusal = null;
        var outcome = await deletion.ExecuteConversationAsync(currentIdentity.User.Id, conversationId,
            async (lease, commit, token) =>
            {
                refusal = await DeleteConversationPhaseAsync(conversationId, configuration, currentIdentity,
                    deletion, lease.AgentId, commit ? DeletionPhase.Commit : DeletionPhase.Check, token, discardQueue);
                // Project terminals close once the deletion is otherwise admitted; the commit
                // phase refuses a terminal opened meanwhile.
                if (refusal is null && !commit && !await terminals.CloseConversationAsync(currentIdentity.User.Id, conversationId))
                    refusal = TerminalCleanupUnconfirmed();
                return refusal is null ? ConversationDeletionStatus.Confirmed : ConversationDeletionStatus.Conflict;
            }, cancellationToken);
        if (outcome != ConversationDeletionStatus.Confirmed) return refusal ?? DeletionFailure(outcome, "conversation", stoppedForDeletion);
        deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        notificationBroadcaster.NotifyAttentionChanged(currentIdentity.User.Id);
        return Results.NoContent();
    }

    // BeforeStop: the checks of a deletion that will first stop the conversation's run (discardQueue), made before
    // anything changes. The run itself and the subagent work it started are not refusals there: stopping the run ends
    // them, and the check after the stop decides.
    private enum DeletionPhase { BeforeStop, Check, Commit }

    private static async Task<IResult?> DeleteConversationPhaseAsync(
        Guid conversationId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        ConversationDeletionSettlement deletion,
        Guid? expectedAgent, DeletionPhase phase,
        CancellationToken cancellationToken, bool discardQueue = true)
    {
        const string boundSql = """
            SELECT 1
            FROM channel_bindings b
            WHERE b.owner_user_id = @owner_user_id
              AND (b.conversation_id = @conversation_id OR EXISTS (
                    SELECT 1 FROM channel_binding_subconversations sc
                    WHERE sc.binding_id=b.id
                      AND sc.owner_user_id=b.owner_user_id
                      AND sc.conversation_id=@conversation_id))
            FOR UPDATE OF b;
            """;
        var activeSql = $"""
            SELECT EXISTS (
                SELECT 1 FROM runs
                WHERE conversation_id = @conversation_id AND status IN ('queued', 'running') AND NOT @stopping
                UNION ALL
                SELECT 1 FROM exec_jobs
                WHERE conversation_id = @conversation_id AND (status IN ('queued', 'running')
                    OR (started_at IS NOT NULL AND process_settled_at IS NULL))),
                EXISTS (SELECT 1 FROM subagent_tasks t WHERE t.child_conversation_id=@conversation_id)
                    OR {SubagentStore.UnfinishedBelowSql("@conversation_id", reports: true)},
                EXISTS (SELECT 1 FROM run_steering_requests
                WHERE conversation_id=@conversation_id AND disposition='queued' AND delivery_status='pending');
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Lock bindings before conversations, matching channel rotation/update lock order.
        // This prevents both a deadlock and the binding FK's ON DELETE CASCADE from
        // silently turning conversation deletion into routing deletion.
        await using (var command = new NpgsqlCommand(boundSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if (await command.ExecuteScalarAsync(cancellationToken) is not null)
                return Results.Conflict(new
                {
                    error = "Cannot delete a conversation while it is active for a channel binding. Start a fresh channel conversation or remove the binding first."
                });
        }
        // The team locks before the conversation's row (SubagentStore.LockTeamsAsync): the cascade deletes its team's members.
        await SubagentStore.LockTeamsAsync(connection, transaction, [conversationId, .. await SubagentStore.TeamsReachedAsync(
            connection, transaction, currentIdentity.User.Id, [conversationId], cancellationToken)], cancellationToken);
        var admission = await deletion.LockRootAsync(
            connection, transaction, currentIdentity.User.Id, conversationId, cancellationToken);
        if (admission.Status == ConversationDeletionStatus.NotFound) return ApiErrors.NotFound("conversation");
        if (admission.Status != ConversationDeletionStatus.Confirmed || (expectedAgent is { } agent && admission.AgentId != agent))
            return Results.Conflict(new { error = "The conversation's agent changed before deletion was admitted. Reload before deleting again." });
        await using (var command = new NpgsqlCommand(activeSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("stopping", phase == DeletionPhase.BeforeStop);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetBoolean(0))
                return Results.Conflict(new { error = "Cannot delete a conversation while it has an active run or queued, running, or process-unsettled background exec job." });
            if (reader.GetBoolean(1) && phase != DeletionPhase.BeforeStop)
                return Results.Conflict(new { error = "Delegated task transcripts are retained with their parent. Parent deletion requires all child execution and background jobs to be settled." });
            // Messages that wait unsent (a queue held behind a stopped run) go only by choice.
            if (reader.GetBoolean(2) && !discardQueue)
                return Results.Conflict(new
                {
                    error = "This conversation has queued messages that were not sent. Delete it with discardQueue=true to discard them, or delete them first.",
                    code = "queue_not_empty"
                });
        }
        if (phase != DeletionPhase.Commit)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        await using (var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM coding_terminals WHERE conversation_id = @conversation_id);", connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
                return Results.Conflict(new { error = "A terminal was opened in this conversation during deletion. Close it and delete again." });
        }
        await ChannelOutboxStore.LockConversationDeliveryAsync(connection, transaction, currentIdentity.User.Id, [conversationId], cancellationToken);
        await ConversationWakeStore.LockConversationRunsAndWakesAsync(connection, transaction, currentIdentity.User.Id, [conversationId], cancellationToken);
        await using (var command = new NpgsqlCommand("DELETE FROM conversations WHERE id = @conversation_id AND owner_user_id = @owner_user_id", connection, transaction) { CommandTimeout = ConversationBranchSchema.DeleteTimeoutSeconds })
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    private static IResult DeletionFailure(ConversationDeletionStatus status, string what, bool stoppedForDeletion = false) => status switch
    {
        ConversationDeletionStatus.NotFound => ApiErrors.NotFound(what),
        ConversationDeletionStatus.Active => Results.Conflict(new
        {
            code = "deletion_cleanup_pending",
            stoppedForDeletion,
            error = stoppedForDeletion
                ? "The run stopped. Harness kept the conversation and put the queued messages on hold. Wait for cleanup, then review the queue before choosing Delete conversation again."
                : $"Harness is still finishing work for this {what}. Nothing was deleted. Wait a moment before trying again. If this persists, contact an Administrator.",
            detail = "Cannot delete while foreground execution cleanup remains owned. Wait for confirmed cleanup or recover the execution runtime."
        }),
        ConversationDeletionStatus.Conflict => Results.Conflict(new { error = "The deletion target changed. Refresh before retrying." }),
        _ => BrowserDeletionUnavailable()
    };

    private static IResult TerminalCleanupUnconfirmed() => Results.Json(new
    {
        error = "Cannot delete until the project terminals are confirmed closed. Data was retained; their cleanup is retried."
    }, statusCode: StatusCodes.Status503ServiceUnavailable);

    private static IResult BrowserDeletionUnavailable() => Results.Json(new
    {
        error = "Cannot delete until browser cleanup is confirmed. Data was retained; recover the execution runtime before retrying."
    }, statusCode: StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> CreateMessageAsync(
        Guid conversationId,
        CreateMessageRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        AssistantDeltaBroadcaster deltaBroadcaster,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Content) || !TextBounds.IsPersistable(request.Content) || request.Content.Length > MaxMessageLength)
        {
            return Invalid($"Content must contain 1 to {MaxMessageLength} characters.");
        }

        const string lockSql = """
            SELECT 1
            FROM conversations
            WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            FOR UPDATE;
            """;
        const string activeRunSql = """
            SELECT EXISTS (
                SELECT 1
                FROM runs
                WHERE conversation_id = @conversation_id
                  AND status IN ('queued', 'running')
            );
            """;
        const string insertSql = """
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
            VALUES (@id, @owner_user_id, @conversation_id, 'user', @content)
            RETURNING id, conversation_id, run_id, role, content, created_at;
            """;

        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;

        await using (var lockCommand = new NpgsqlCommand(lockSql, connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("conversation_id", conversationId);
            lockCommand.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            if (await lockCommand.ExecuteScalarAsync(cancellationToken) is null)
            {
                return ApiErrors.NotFound("conversation");
            }
        }

        await using (var activeRunCommand = new NpgsqlCommand(activeRunSql, connection, transaction))
        {
            activeRunCommand.Parameters.AddWithValue("conversation_id", conversationId);
            if ((bool)(await activeRunCommand.ExecuteScalarAsync(cancellationToken))!)
            {
                return Results.Conflict(new
                {
                    error = "Cannot post a message while this conversation has a queued or running run."
                });
            }
        }

        MessageResponse response;
        await using (var insertCommand = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insertCommand.Parameters.AddWithValue("id", Guid.NewGuid());
            insertCommand.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            insertCommand.Parameters.AddWithValue("conversation_id", conversationId);
            insertCommand.Parameters.AddWithValue("content", request.Content);
            await using var reader = await insertCommand.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            response = new MessageResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                null,
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDateTime(5), []);
        }

        await transaction.CommitAsync(cancellationToken);
        deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        return Results.Json(response, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ListRunsAsync(
        Guid conversationId,
        Guid? fromRunId,
        int? fromRunSequence,
        Guid? beforeRunId,
        int? beforeRunSequence,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        RunExecutionSettlement settlement,
        CancellationToken cancellationToken)
    {
        // A window that reaches the newest run also lists every queued or running run, however old: whether the
        // conversation is busy never depends on how much history a reader has loaded.
        var window = new HistoryWindow(fromRunId, fromRunSequence, beforeRunId, beforeRunSequence);
        if (window.Error is { } invalidWindow) return Invalid(invalidWindow);
        var sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            ){(window.Narrowed ? HistoryWindow.CursorsExistSql : "")};

            SELECT id, owner_user_id, conversation_id, status,
                   created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens, cache_write_prompt_tokens, provider_metrics,
                   provider_id, provider_name, provider_model, provider_reasoning_effort, stop_reason,
                   {RunResponse.WakeSql("runs")},
                   {RunResponse.ProviderWaitSql}
            FROM runs
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
            {(window.Narrowed ? $"AND ({HistoryWindow.RunSql("runs")} OR @before_run_id::uuid IS NULL AND status IN ('queued', 'running'))" : "")}
            ORDER BY created_at, id;
            """;

        var runs = new List<RunResponse>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        if (window.Narrowed) window.AddParameters(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0))
        {
            return ApiErrors.NotFound("conversation");
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(RunResponse.Read(reader, settlement: settlement));
        }

        return Results.Ok(runs);
    }

    private static async Task<IResult> CreateTurnAsync(
        Guid conversationId,
        CreateTurnRequest request,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        ConversationTurnAdmissionService turnAdmission,
        CancellationToken cancellationToken)
    {
        var attachmentIds = request.AttachmentIds?.ToArray() ?? [];
        var content = string.IsNullOrWhiteSpace(request.Content) && attachmentIds.Length > 0
            ? "Attached file(s) for review."
            : request.Content;
        if (TurnRequestError(content, request.RequestId) is { } invalid) return Invalid(invalid);

        var outcome = await turnAdmission.AdmitAsync(
            currentIdentity.User.Id, conversationId, content!, request.RequestId,
            attachmentIds,
            cancellationToken, request.AnswerToQuestionId, request.ResumeRunId, skillIds: request.SkillIds);
        if (AdmissionFailure(outcome) is { } failure) return failure;
        return Results.Json(
            await ReadAdmittedTurnAsync(configuration, currentIdentity.User.Id, outcome, cancellationToken),
            statusCode: StatusCodes.Status202Accepted);
    }

    // Turn content and request-ID bounds, shared by turns and edited turns.
    internal static string? TurnRequestError(string? content, string? requestId)
    {
        if (string.IsNullOrWhiteSpace(content) || !TextBounds.IsPersistable(content) || content.Length > MaxMessageLength)
            return $"Content must contain 1 to {MaxMessageLength} characters.";
        if (requestId is not null &&
            (string.IsNullOrWhiteSpace(requestId) ||
             !TextBounds.IsPersistable(requestId) || requestId.Length > MaxTurnRequestIdLength ||
             requestId != requestId.Trim()))
            return $"Request ID must contain 1 to {MaxTurnRequestIdLength} characters without leading or trailing whitespace.";
        return null;
    }

    // The HTTP form of a refused turn admission, shared by turns, command turns and edited turns.
    internal static IResult? AdmissionFailure(ConversationTurnAdmissionOutcome outcome) => outcome.Status switch
    {
        ConversationTurnAdmissionStatus.SubagentReadOnly => Results.Conflict(new { error = "This is a delegated task transcript. Continue work through its parent conversation.", code = "subagent_read_only" }),
        ConversationTurnAdmissionStatus.NotFound => Results.NotFound(new
        {
            error = "This conversation no longer exists. It may have been deleted from another tab or device.",
            code = "conversation_not_found"
        }),
        ConversationTurnAdmissionStatus.ContentConflict => Results.Conflict(new
        {
            error = "An earlier attempt to send this message was already accepted with different text. Reload the conversation to see what was sent; delete this copy, or send the new text as a separate message.",
            code = "request_content_conflict"
        }),
        ConversationTurnAdmissionStatus.AttachmentConflict => Results.Conflict(new
        {
            error = "One or more attachments are unavailable, belong to another conversation, exceed the turn limits, or differ from the original request."
        }),
        // Names the refused skills (unavailableSkills: id and title, null for one that no longer exists).
        ConversationTurnAdmissionStatus.SkillConflict => Results.Conflict(new
        {
            error = SkillStore.UnavailableText(outcome.UnavailableSkills),
            code = "skill_unavailable",
            unavailableSkills = (outcome.UnavailableSkills ?? []).Select(skill => new { id = skill.Id, title = skill.Title }).ToArray()
        }),
        // Names the provider, the cause and the fix (a disabled personal default keeps applying to new conversations).
        ConversationTurnAdmissionStatus.ProviderDisabled or ConversationTurnAdmissionStatus.ProviderUnsupported => Results.Conflict(new
        {
            error = outcome.RefusedProvider!.OwnerMessage(outcome.Status)
        }),
        ConversationTurnAdmissionStatus.Busy => Results.Conflict(new
        {
            error = "This conversation already has a queued or running run.",
            code = "conversation_busy"
        }),
        ConversationTurnAdmissionStatus.CompactionPending => Results.Conflict(new
        {
            error = "Conversation compaction is still in progress. Wait for it to finish before sending a turn.",
            code = "conversation_compaction_pending"
        }),
        ConversationTurnAdmissionStatus.WakePending => Results.Conflict(new
        {
            error = "A ready internal conversation event has priority over this queued turn.",
            code = "conversation_wake_pending"
        }),
        ConversationTurnAdmissionStatus.ScopeSelectionRequired => Results.Conflict(new
        {
            error = "Choose the ordinary conversation or a known scheduled occurrence to resume. If historical isolation is unknown, start a new occurrence.",
            code = "scope_selection_required"
        }),
        ConversationTurnAdmissionStatus.StaleQuestion => Results.Conflict(new
        {
            error = "This question is no longer pending: it was already answered or dismissed.",
            code = "stale_question"
        }),
        ConversationTurnAdmissionStatus.RequestConflict => Results.Conflict(new
        {
            error = "This message was already sent to this conversation in another form. Reload the conversation to see it before sending it again.",
            code = "request_conflict"
        }),
        ConversationTurnAdmissionStatus.SelectionChanged => Results.Conflict(new
        {
            error = "The conversation's model selection changed while the command was prepared. Try it again.",
            code = "selection_changed"
        }),
        _ => null
    };

    internal static async Task<TurnResponse> ReadAdmittedTurnAsync(
        IConfiguration configuration,
        Guid ownerUserId,
        ConversationTurnAdmissionOutcome outcome,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT m.id, m.conversation_id, m.run_id, m.run_sequence, m.role, m.content, m.created_at,
                   r.id, r.owner_user_id, r.conversation_id, r.status,
                   r.created_at, r.started_at, r.completed_at, r.error,
                   r.prompt_tokens, r.completion_tokens, r.total_tokens, r.cached_prompt_tokens, r.cache_write_prompt_tokens, r.provider_metrics,
                   r.provider_id, r.provider_name, r.provider_model, r.provider_reasoning_effort, r.stop_reason,
                   {RunResponse.WakeSql("r")}
            FROM runs r
            INNER JOIN messages m
                ON m.run_id = r.id
               AND m.owner_user_id = r.owner_user_id
               AND m.conversation_id = r.conversation_id
               AND m.role = 'user'
            WHERE r.owner_user_id = @owner_user_id AND r.id = @run_id
              AND m.id = @message_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("run_id", outcome.RunId!.Value);
        command.Parameters.AddWithValue("message_id", outcome.MessageId!.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException(
                "Admitted turn could not be read after its durable commit.");
        var message = new MessageResponse(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
            reader.GetString(4), reader.GetString(5), reader.GetDateTime(6), []);
        var run = RunResponse.Read(reader, 7);
        await reader.DisposeAsync();
        message = message with { Attachments = await ReadMessageAttachmentsAsync(connection, ownerUserId, message.Id, cancellationToken) };
        message = message with
        {
            Skills = (await MessageSkillChips.ReadForMessagesAsync(connection, ownerUserId, message.ConversationId, [message.Id], cancellationToken))
                ?.GetValueOrDefault(message.Id)
        };
        return new TurnResponse(message, run);
    }

    private static async Task<IResult> GetRunAsync(
        Guid runId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        RunExecutionSettlement settlement,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT id, owner_user_id, conversation_id, status,
                   created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens, cache_write_prompt_tokens, provider_metrics,
                   provider_id, provider_name, provider_model, provider_reasoning_effort, stop_reason,
                   {RunResponse.WakeSql("runs")},
                   {RunResponse.ProviderWaitSql}
            FROM runs
            WHERE id = @id AND owner_user_id = @owner_user_id;
            """;

        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Results.Ok(RunResponse.Read(reader, settlement: settlement)) : ApiErrors.NotFound("run");
    }

    private static async Task<IResult> ListToolExecutionsAsync(
        Guid runId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM runs
                WHERE id = @run_id AND owner_user_id = @owner_user_id
            );

            SELECT id, owner_user_id, agent_id, conversation_id, run_id,
                   sequence, run_sequence, provider_call_id, provider_turn_id,
                   provider_tool_name, provider_arguments_json,
                   command, status, stdout, stderr,
                   error, exit_code, requested_at, started_at, completed_at,
                   NOT {TranscriptVisibility.ToolSql("tool_executions")}{MovedCommandResponse.Sql("tool_executions")}
            FROM tool_executions
            WHERE run_id = @run_id AND owner_user_id = @owner_user_id
            ORDER BY run_sequence, id;
            """;

        var executions = new List<ToolExecutionResponse>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0))
        {
            return ApiErrors.NotFound("run");
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            executions.Add(ToolExecutionResponse.Read(reader));
        }

        return Results.Ok(executions);
    }

    /// <summary>
    /// The conversation's tool rows. <c>includeOutput</c> is <c>true</c> (the default) or
    /// <c>false</c>; without output, older succeeded rows carry <c>stdoutBytes</c>/<c>stderrBytes</c>
    /// instead of their text (see <see cref="ToolOutputColumns"/>), read by ID through
    /// <c>.../tool-executions/output</c>.
    /// </summary>
    private static async Task<IResult> ListConversationToolExecutionsAsync(
        Guid conversationId,
        string? includeOutput,
        Guid? fromRunId,
        int? fromRunSequence,
        Guid? beforeRunId,
        int? beforeRunSequence,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        if (!TryParseIncludeFlag(includeOutput, out var withOutput))
            return Invalid("includeOutput must be true or false.");
        var window = new HistoryWindow(fromRunId, fromRunSequence, beforeRunId, beforeRunSequence);
        if (window.Error is { } invalidWindow) return Invalid(invalidWindow);
        var sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            ){(window.Narrowed ? HistoryWindow.CursorsExistSql : "")};

            SELECT te.id, te.owner_user_id, te.agent_id, te.conversation_id, te.run_id,
                   te.sequence, te.run_sequence, te.provider_call_id, te.provider_turn_id,
                   te.provider_tool_name, te.provider_arguments_json,
                   te.command, te.status,
                   {ToolOutputColumns.Output("te", withOutput)}, te.error, te.exit_code, te.requested_at, te.started_at,
                   te.completed_at, NOT {TranscriptVisibility.ToolSql("te")}{MovedCommandResponse.Sql("te")}{ToolOutputColumns.Sizes("te", withOutput)}
            FROM runs recent_runs
            CROSS JOIN LATERAL (
                SELECT id, owner_user_id, agent_id, conversation_id, run_id,
                       sequence, run_sequence, provider_call_id, provider_turn_id,
                       provider_tool_name, provider_arguments_json,
                       command, status, stdout, stderr,
                       error, exit_code, requested_at, started_at, completed_at
                FROM tool_executions
                WHERE run_id = recent_runs.id
                  AND owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id
                  {(window.Narrowed ? $"AND {HistoryWindow.SequenceSql("recent_runs", "tool_executions")}" : "")}
                ORDER BY run_sequence, id
            ) te
            WHERE recent_runs.conversation_id = @conversation_id
              AND recent_runs.owner_user_id = @owner_user_id
              {(window.Narrowed ? $"AND {HistoryWindow.RowRunSql("recent_runs")}" : "")}
            ORDER BY recent_runs.created_at, recent_runs.id, te.run_sequence, te.id;
            """;

        var executions = new List<ToolExecutionResponse>();
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        if (window.Narrowed) window.AddParameters(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            executions.Add(ToolExecutionResponse.Read(reader));
        }
        return Results.Ok(executions);
    }

    /// <summary>
    /// Output of up to <see cref="MaxContentReadIds"/> tool rows of one owned conversation, as
    /// <c>[{ id, stdout, stderr }]</c> in (requested_at, id) order; <c>ids</c> follows the reasoning
    /// content read. IDs naming no row of this conversation and owner are absent from the result.
    /// </summary>
    private static async Task<IResult> ListToolOutputAsync(
        Guid conversationId,
        string? ids,
        HttpResponse response,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "private, no-store";
        if (!TryParseContentIds(ids, out var requested))
            return Invalid($"ids must list 1 to {MaxContentReadIds} tool execution UUIDs separated by commas.");
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM conversations
                WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            );

            SELECT id, stdout, stderr
            FROM tool_executions
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
              AND id = ANY(@ids)
            ORDER BY requested_at, id;
            """;
        var outputs = new List<ToolOutputResponse>(requested.Length);
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
        command.Parameters.AddWithValue("ids", requested);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            outputs.Add(new ToolOutputResponse(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        return Results.Ok(outputs);
    }

    // The Team tab: the team's board posts and messages, read-only (SubagentStore.ReadTeamMessagesAsync).
    // A cursor timestamp without an offset is UTC, as the values the server returns are, never the server's
    // local zone, which follows the node.
    internal static bool TryParseTeamCursorTime(string text, out DateTime utc)
    {
        var parsed = DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var value);
        utc = parsed ? value.UtcDateTime : default;
        return parsed;
    }

    private static async Task<IResult> ListTeamMessagesAsync(
        Guid conversationId,
        HttpContext context,
        CurrentIdentity currentIdentity,
        SubagentStore subagents,
        CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        SubagentStore.TeamMessageCursor? before = null;
        if (query.Keys.Any(key => key is not ("before" or "beforeId")) || query["before"].Count > 1 || query["beforeId"].Count > 1
            || query["before"].Count != query["beforeId"].Count)
            return Invalid("The only query parameters are before (an ISO 8601 timestamp) and beforeId (a message id), together.");
        if (query["before"].Count == 1)
        {
            if (!TryParseTeamCursorTime(query["before"].ToString(), out var parsed))
                return Invalid("before must be an ISO 8601 timestamp.");
            if (!Guid.TryParseExact(query["beforeId"].ToString(), "D", out var id))
                return Invalid("beforeId must be a message id.");
            before = new(parsed, id);
        }
        var page = await subagents.ReadTeamMessagesAsync(currentIdentity.User.Id, conversationId, before, cancellationToken);
        return page is null ? ApiErrors.NotFound("conversation") : Results.Ok(page);
    }

    // The children a parent transcript row refers to (SubagentStore.ReadLinkedAsync); the live list is in the snapshot.
    private static async Task<IResult> ListLinkedSubagentsAsync(
        Guid conversationId,
        HttpContext context,
        CurrentIdentity currentIdentity,
        SubagentStore subagents,
        CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        static Guid? Selector(Microsoft.Extensions.Primitives.StringValues values, out bool valid)
        {
            valid = values.Count <= 1;
            if (values.Count != 1) return null;
            valid = Guid.TryParse(values.ToString(), out var id);
            return valid ? id : null;
        }
        var toolExecutionId = Selector(query["toolExecutionId"], out var toolValid);
        // A member by UUID, or by handle as a report names it.
        var subagentValues = query["subagent"];
        var subagent = subagentValues.Count == 1 ? subagentValues.ToString() : null;
        var subagentValid = subagentValues.Count == 0
            || (subagent is not null && (Guid.TryParse(subagent, out _) || SubagentTools.IsHandle(subagent)));
        if (!subagentValid || !toolValid || subagent is null == toolExecutionId is null
            || query.Keys.Any(key => key is not ("subagent" or "toolExecutionId")))
            return Invalid("Give exactly one of subagent (a UUID or handle) or toolExecutionId (a UUID).");
        var items = await subagents.ReadLinkedAsync(currentIdentity.User.Id, conversationId, subagent, toolExecutionId, cancellationToken);
        return items is null ? ApiErrors.NotFound("conversation") : Results.Ok(new { items });
    }

    private static async Task<IResult> CancelRunAsync(
        Guid runId,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        RunCancellationCoordinator cancellationCoordinator,
        AssistantDeltaBroadcaster deltaBroadcaster,
        CancellationToken cancellationToken)
    {
        var existingSql = $"""
            SELECT id, owner_user_id, conversation_id, status,
                   created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens, cache_write_prompt_tokens, provider_metrics,
                   provider_id, provider_name, provider_model, provider_reasoning_effort, stop_reason,
                   {RunResponse.WakeSql("runs")}
            FROM runs
            WHERE id = @id AND owner_user_id = @owner_user_id;
            """;

        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var mutation = await ConversationStop.StopRunAsync(connection, transaction, currentIdentity.User.Id, runId, cancellationToken);

        if (mutation is null)
        {
            await using var existing = new NpgsqlCommand(existingSql, connection, transaction);
            existing.Parameters.AddWithValue("id", runId);
            existing.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("run");
            var conversationId = reader.GetGuid(2);
            await reader.DisposeAsync();
            // A Stop that comes just after a turn ended still ends the work: a goal does not start the next one.
            if (await ConversationGoals.SetStatusAsync(connection, transaction, currentIdentity.User.Id, conversationId, "paused", "Stopped.",
                    cancellationToken, "active"))
            {
                await transaction.CommitAsync(cancellationToken);
                deltaBroadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
            }
            return Results.Conflict(new { error = "This run has already finished, so there is nothing to stop.", code = "run_terminal" });
        }

        RunResponse response;
        await using (var existing = new NpgsqlCommand(existingSql, connection, transaction))
        {
            existing.Parameters.AddWithValue("id", runId);
            existing.Parameters.AddWithValue("owner_user_id", currentIdentity.User.Id);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Cancelled run disappeared before commit.");
            response = RunResponse.Read(reader);
        }
        await transaction.CommitAsync(cancellationToken);

        // A non-null start time means claim won before cancellation. Signal an active
        // registration; the worker rechecks durable cancellation after registering.
        if (mutation.StartedAt is not null) cancellationCoordinator.Cancel(runId);
        deltaBroadcaster.NotifyDurableStateChanged(
            response.OwnerUserId, response.ConversationId);
        deltaBroadcaster.Complete(response.OwnerUserId, response.ConversationId, response.Id);
        return Results.Ok(response);
    }

    private static async Task<IResult> SteerRunAsync(
        Guid runId,
        SteerRunRequest request,
        CurrentIdentity currentIdentity,
        RunSteeringService steeringService,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Content)
            || !TextBounds.IsPersistable(request.Content) || request.Content.Length > MaxMessageLength)
            return Invalid($"Content must contain 1 to {MaxMessageLength} characters.");
        if (string.IsNullOrWhiteSpace(request.RequestId)
            || !TextBounds.IsPersistable(request.RequestId) || request.RequestId.Length > MaxTurnRequestIdLength
            || request.RequestId != request.RequestId.Trim())
            return Invalid(
                $"Request ID must contain 1 to {MaxTurnRequestIdLength} characters without leading or trailing whitespace.");

        if (request.AnswerToQuestionId is not null || request.ResumeRunId is not null)
            return Invalid("Question answers and occurrence follow-ups must be submitted as bound turns, not steering instructions.");
        if (ConversationTurnQueueEndpoints.VersionError(request.ExpectedQueueVersion) is { } versionError) return versionError;

        var outcome = await steeringService.ApplyAsync(
            currentIdentity.User.Id, runId, request.RequestId, request.Content,
            cancellationToken, request.SkillIds, request.ExpectedQueueVersion);
        return outcome.Status switch
        {
            RunSteeringRequestStatus.Steered => Results.Accepted(
                $"/api/runs/{runId}", new { disposition = "steered" }),
            // Harness owns delivery from here: the next tool-group boundary of this
            // run, or the conversation's next turn if the run ends first.
            RunSteeringRequestStatus.Pending => Results.Accepted(
                $"/api/runs/{runId}", new { disposition = "pending" }),
            RunSteeringRequestStatus.NextTurn => Results.Accepted(
                $"/api/runs/{outcome.NextRunId}", new { disposition = "next_turn", runId = outcome.NextRunId }),
            RunSteeringRequestStatus.Restart when request.ExpectedQueueVersion is not null => Results.Accepted(
                $"/api/runs/{runId}", new { disposition = "restart", outcome.QueueRetained }),
            RunSteeringRequestStatus.Restart => Results.Accepted(
                $"/api/runs/{runId}", new { disposition = "restart" }),
            RunSteeringRequestStatus.QueueEntryGone => ConversationTurnQueueEndpoints.EntryGone(),
            RunSteeringRequestStatus.QueueEntryChanged => ConversationTurnQueueEndpoints.EntryChanged(),
            RunSteeringRequestStatus.DeliveryInProgress => Results.Conflict(new
            {
                error = "Harness is still delivering this message. Wait for it to finish, then retry to check the result.",
                code = "steering_in_progress"
            }),
            RunSteeringRequestStatus.NotFound => ApiErrors.NotFound("run"),
            RunSteeringRequestStatus.Terminal => Results.Conflict(new
            {
                error = "This run is already terminal; send the queued message as a new turn.",
                code = "run_terminal"
            }),
            RunSteeringRequestStatus.ContentConflict => Results.Conflict(new
            {
                error = "This request ID was already used with different steering content.",
                code = "request_content_conflict"
            }),
            RunSteeringRequestStatus.TranscriptLimit => Results.Conflict(new
            {
                error = "The current turn cannot accept more steering text; send the queued message as a new turn.",
                code = "transcript_limit"
            }),
            RunSteeringRequestStatus.SkillUnavailable => AdmissionFailure(new(ConversationTurnAdmissionStatus.SkillConflict, UnavailableSkills: outcome.UnavailableSkills))!,
            RunSteeringRequestStatus.QueuedWithFiles => Results.Conflict(new
            {
                error = "This queued message has files, and files are sent with a turn of their own, not as steering. It stays queued.",
                code = "queued_with_files"
            }),
            _ => throw new InvalidOperationException(
                $"Unexpected run steering outcome '{outcome.Status}'.")
        };
    }

    private static async Task<IResult> ListExecJobsAsync(
        Guid conversationId, IConfiguration configuration, CurrentIdentity identity,
        ExecJobStore execJobStore, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner);
            SELECT id, command, status, created_at, started_at, completed_at, exit_code, error,
                   stdout_bytes, stderr_bytes, stdout_path, stderr_path, timeout_seconds, process_settled_at,
                   device_id AS node_id, (SELECT d.hostname FROM companion_devices d WHERE d.id=exec_jobs.device_id) AS node_label
            FROM exec_jobs WHERE conversation_id=@conversation AND owner_user_id=@owner
              -- A session of the running run lists with that run's sessions, as a Harness session does.
              AND NOT (pty_rows IS NOT NULL AND EXISTS (SELECT 1 FROM runs session_run
                  WHERE session_run.id = originating_run_id AND session_run.status = 'running'))
            ORDER BY created_at DESC, id DESC LIMIT 100;
            """;
        var rows = new List<ExecJobResponse>();
        var capacity = await execJobStore.ReadCapacityAsync(identity.User.Id, cancellationToken);
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add(ReadExecJob(reader, conversationId, capacity));
        return Results.Ok(rows);
    }

    private static async Task<IResult> GetExecJobAsync(
        Guid conversationId, Guid jobId, IConfiguration configuration, CurrentIdentity identity,
        ExecutionRootResolver executionRoots, ExecJobStore execJobStore, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, command, status, created_at, started_at, completed_at, exit_code, error,
                   stdout_bytes, stderr_bytes, stdout_path, stderr_path, agent_id, timeout_seconds, process_settled_at,
                   device_id AS node_id, (SELECT d.hostname FROM companion_devices d WHERE d.id=exec_jobs.device_id) AS node_label
            FROM exec_jobs WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner;
            """;
        var capacity = await execJobStore.ReadCapacityAsync(identity.User.Id, cancellationToken);
        ExecJobResponse response;
        Guid agentId;
        // Closed before the root: resolving it can probe a remote project share.
        await using (var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", identity.User.Id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("background command");
            response = ReadExecJob(reader, conversationId, capacity);
            agentId = reader.GetGuid(12);
        }
        var agentWorkspace = (await executionRoots.ResolveAsync(identity.User.Id, agentId, conversationId, cancellationToken)).ServerPath;
        var stdoutTail = ExecJobStore.ReadTail(
            agentWorkspace, conversationId, jobId, response.StdoutPath, "stdout.log");
        var stderrTail = ExecJobStore.ReadTail(
            agentWorkspace, conversationId, jobId, response.StderrPath, "stderr.log");
        return Results.Ok(response with
        {
            StdoutBytes = Math.Max(response.StdoutBytes, stdoutTail.Bytes),
            StderrBytes = Math.Max(response.StderrBytes, stderrTail.Bytes),
            StdoutTail = stdoutTail.Text,
            StderrTail = stderrTail.Text,
            StdoutTailAvailable = stdoutTail.Available,
            StderrTailAvailable = stderrTail.Available,
            StdoutTailError = stdoutTail.Error,
            StderrTailError = stderrTail.Error,
            StdoutTruncated = Math.Max(response.StdoutBytes, stdoutTail.Bytes)
                > ExecJobStore.TailBytes,
            StderrTruncated = Math.Max(response.StderrBytes, stderrTail.Bytes)
                > ExecJobStore.TailBytes
        });
    }

    private static async Task<IResult> CancelExecJobAsync(
        Guid conversationId, Guid jobId, CurrentIdentity identity,
        ExecJobStore execJobStore, CancellationToken cancellationToken)
    {
        var result = await execJobStore.CancelAsync(
            identity.User.Id, conversationId, jobId, cancellationToken);
        if (!result.Found) return ApiErrors.NotFound("background command");
        if (!result.Cancelled)
            return Results.Conflict(new
            {
                error = "Background exec job is already terminal.",
                status = result.Status
            });
        return Results.Ok(new ExecJobResponse(
            result.JobId, result.Command!, result.Status, result.CreatedAt!.Value,
            result.StartedAt, result.CompletedAt, result.ExitCode, result.Error,
            result.StdoutBytes, result.StderrBytes,
            ExecJobStore.VisibleOutputPath(
                conversationId, jobId, result.StdoutPath, "stdout.log"),
            ExecJobStore.VisibleOutputPath(
                conversationId, jobId, result.StderrPath, "stderr.log"),
            "", "", result.StdoutBytes > ExecJobStore.TailBytes,
            result.StderrBytes > ExecJobStore.TailBytes,
            ExecJobSchedulingPolicy.Describe(result.Status, result.StartedAt is not null, result.TimeoutSeconds!.Value, result.Capacity!, result.ProcessSettledAt is not null)));
    }

    /// <summary>Whether the call is a command this server runs in the foreground, which can move to the background.</summary>
    private static IResult GetBackgroundMove(
        Guid conversationId, Guid executionId, CurrentIdentity identity, ForegroundCommands commands) =>
        Results.Ok(new { available = commands.IsRunning(identity.User.Id, conversationId, executionId) });

    /// <summary>Moves a running command to the background. Its job has the call's ID; asking again after that changes nothing.</summary>
    private static async Task<IResult> MoveToBackgroundAsync(
        Guid conversationId, Guid executionId, CurrentIdentity identity, ForegroundCommands commands, CancellationToken cancellationToken)
    {
        var move = await commands.MoveAsync(identity.User.Id, conversationId, executionId, cancellationToken);
        return move.State switch
        {
            ForegroundCommands.MoveState.Moved => Results.Ok(new { jobId = executionId }),
            ForegroundCommands.MoveState.NotFound => ApiErrors.NotFound("tool call"),
            _ => Results.Conflict(new { error = move.Error })
        };
    }

    private static async Task<IResult> SettleExecJobAsync(Guid conversationId, Guid jobId, CurrentIdentity identity,
        ExecJobStore store, CancellationToken token)
    {
        var result = await store.SettleAsync(identity.User.Id, conversationId, jobId, token);
        if (!result.Found) return ApiErrors.NotFound("background command");
        if (!result.Confirmed) return Results.Conflict(new
        { code = "background_execution_settlement_unconfirmed", error = result.Error, jobId, settlementConfirmed = false });
        return Results.Ok(new { jobId, settlementConfirmed = true });
    }

    private static ExecJobResponse ReadExecJob(NpgsqlDataReader reader, Guid conversationId, ExecJobSchedulingPolicy.Capacity capacity)
    {
        var jobId = reader.GetGuid(0);
        return new(
        jobId, reader.GetString(1), reader.GetString(2), reader.GetDateTime(3),
        reader.IsDBNull(4) ? null : reader.GetDateTime(4), reader.IsDBNull(5) ? null : reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetInt64(8), reader.GetInt64(9),
        ExecJobStore.VisibleOutputPath(conversationId, jobId, reader.IsDBNull(10) ? null : reader.GetString(10), "stdout.log"),
        ExecJobStore.VisibleOutputPath(conversationId, jobId, reader.IsDBNull(11) ? null : reader.GetString(11), "stderr.log"), "", "",
        reader.GetInt64(8) > ExecJobStore.TailBytes, reader.GetInt64(9) > ExecJobStore.TailBytes,
        ExecJobSchedulingPolicy.Describe(reader.GetString(2), !reader.IsDBNull(4), reader.GetInt32(reader.GetOrdinal("timeout_seconds")), capacity,
            !reader.IsDBNull(reader.GetOrdinal("process_settled_at"))),
        NodeId: reader.IsDBNull(reader.GetOrdinal("node_id")) ? null : reader.GetGuid(reader.GetOrdinal("node_id")),
        NodeLabel: reader.IsDBNull(reader.GetOrdinal("node_label")) ? null : reader.GetString(reader.GetOrdinal("node_label")));
    }

    private static async Task<IReadOnlyList<AttachmentMetadata>> ReadMessageAttachmentsAsync(
        NpgsqlConnection connection, Guid ownerUserId, Guid messageId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, original_file_name, kind, media_type, byte_length,
                   encode(sha256, 'hex'), workspace_relative_path, created_at, source_tool_execution_id
            FROM message_attachments
            WHERE owner_user_id=@owner AND message_id=@message
            ORDER BY ordinal;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("message", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<AttachmentMetadata>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add(AttachmentMetadata.Read(reader));
        return result;
    }

    private static IResult Invalid(string error) => Results.BadRequest(new { error });

    // Gender (AgentGender): "female", "male" or null; omitted on create is not set, omitted on update keeps it (an
    // element, so an omitted field and a JSON null differ).
    internal sealed record CreateAgentRequest(string? Name, string? SystemPrompt, int? StepLimit = null, JsonElement Gender = default, int? BackgroundAfterSeconds = null,
        int? SubagentNumber = null);
    internal sealed record CreateConversationRequest(string? Title);
    internal sealed record CreateMessageRequest(string? Content);
    internal sealed record CreateTurnRequest(
        string? Content, string? RequestId, IReadOnlyList<Guid>? AttachmentIds, Guid? AnswerToQuestionId = null, Guid? ResumeRunId = null,
        IReadOnlyList<Guid>? SkillIds = null);
    // SkillIds: skills attached to the instruction (at most three), joined to the run's message when it is delivered.
    internal sealed record SteerRunRequest(string? Content, string? RequestId, Guid? AnswerToQuestionId = null, Guid? ResumeRunId = null,
        IReadOnlyList<Guid>? SkillIds = null, string? ExpectedQueueVersion = null);
    internal sealed record ConversationProviderSelectionRequest(Guid ProviderId, string? Model, string? ReasoningEffort);
    internal sealed record ContextEstimateRequest(string? CandidateMessage, Guid? ResumeRunId = null);
    internal sealed record ProviderMutationRequest(
        string? Name, string? Type, string? BaseUrl, string? Model,
        int RequestTimeoutSeconds, [property: System.Text.Json.Serialization.JsonRequired] bool Enabled, int DisplayOrder,
        int? EmbeddingDimensions, JsonElement? Configuration, ProviderCredentialInput? Credential = null,
        // Model discovery only: the provider being edited, whose kept credential is lent to its own origin.
        Guid? ProviderId = null,
        // Shared editor only. A concurrent role assignment can turn an ordinary
        // endpoint edit into a change of destination for submitted feedback.
        FeedbackCurationExpectation? ExpectedFeedbackCuration = null);

    internal sealed record FeedbackCurationExpectation(
        [property: System.Text.Json.Serialization.JsonRequired] bool Assigned, string? BaseUrl = null, string? Model = null);

    // Only HTTP provider kinds (a base URL field) take a credential.
    private static bool TakesCredential(ProviderPluginDescriptor descriptor) =>
        descriptor.ConfigurationFields.Any(field => field.Projection == ProviderConfigurationProjection.BaseUrl);

    private static bool TryNormalizeProviderRequest(
        ProviderMutationRequest request,
        ProviderPluginDescriptor descriptor,
        out ProviderConfigInput? input,
        out string? error,
        ProviderUseFor? currentUseFor = null)
    {
        if (request.Configuration is not { } configuration)
            return ProviderConfig.TryNormalize(
                request.Name, request.Type, request.BaseUrl, request.Model,
                request.RequestTimeoutSeconds, request.Enabled, request.DisplayOrder,
                request.EmbeddingDimensions, descriptor, out input, out error, currentUseFor);

        if (!ProviderConfig.TryNormalize(
                request.Name, request.Type, request.Model,
                request.RequestTimeoutSeconds, request.Enabled, request.DisplayOrder,
                configuration, descriptor, out input, out error, currentUseFor))
            return false;

        if (request.BaseUrl is not null
            && (!ProviderConfig.TryNormalizeBaseUrl(request.BaseUrl, out var legacyBaseUrl)
                || !string.Equals(legacyBaseUrl!.AbsoluteUri, input!.BaseUrl,
                    StringComparison.Ordinal))
            || request.EmbeddingDimensions is not null
            && request.EmbeddingDimensions != input!.EmbeddingDimensions)
        {
            input = null;
            error = "Legacy provider configuration projections conflict with configuration.";
            return false;
        }
        return true;
    }
    internal sealed record ReorderProvidersRequest(IReadOnlyList<Guid>? ProviderIds);
    private sealed record ProviderResponse(
        Guid Id, Guid? OwnerUserId, string Name, string Type, string? BaseUrl, string Model,
        int RequestTimeoutSeconds, bool Enabled, int DisplayOrder, int? EmbeddingDimensions,
        JsonElement Configuration,
        bool IsDefaultChat, bool IsDefaultCompaction, bool IsDefaultMemoryCurator,
        bool IsDefaultEmbedding, bool IsDefaultSpeechToText, bool IsDefaultTextToSpeech,
        bool IsDefaultImageGeneration, bool IsDefaultSkillLearning,
        bool Retiring, ProviderCredentialSummary Credential,
        // The Use for setting (ProviderUsage), or null for a type without it; also in Configuration.
        IReadOnlyList<string>? UseFor = null, bool IsDefaultMusicGeneration = false, bool IsDefaultSoundEffectGeneration = false,
        bool IsDefaultReranking = false, bool IsDefaultFeedbackCuration = false,
        // Feedback curation sends feedback text and screenshots to the provider: true when its address is outside the
        // local network (FeedbackCurationProvider.LeavesNetwork), so Settings warns before it is chosen.
        bool LeavesNetwork = false,
        // Another model answered embeddings under unchanged settings (EmbeddingSpaceGuard.RecordAsync): when Harness noticed,
        // and the dimensions before. Both null otherwise.
        DateTime? EmbeddingSpaceChangedAt = null, int? EmbeddingPreviousDimensions = null);
    private sealed record SharedProvidersResponse(IReadOnlyList<ProviderResponse> Providers, IReadOnlyList<string> UnavailableDefaultRoles);
    // What a consumer sees: no endpoint, no raw configuration of a shared service, no credential. Configuration appears
    // only on the caller's own native rows, where it is limited to the plugin's supported fields.
    private sealed record VisibleProviderResponse(
        Guid Id, string Scope, string Name, string Type, string Model,
        int RequestTimeoutSeconds, bool Enabled, int DisplayOrder, int? EmbeddingDimensions,
        JsonElement? Configuration,
        bool IsDefaultChat, bool IsDefaultCompaction, bool IsDefaultMemoryCurator,
        bool IsDefaultEmbedding, bool IsDefaultSpeechToText, bool IsDefaultTextToSpeech,
        bool IsDefaultImageGeneration, bool IsDefaultSkillLearning,
        bool IsPersonalDefaultChat,
        // The Use for setting even for a shared row, whose configuration is not shown, so pickers can honour it.
        IReadOnlyList<string>? UseFor = null);
    private sealed record ProviderModelsResponse(
        Guid ProviderId,
        string ProviderType,
        string Availability,
        string? Error,
        IReadOnlyList<ProviderModelResponse> Models,
        ComposerMediaLimits? Media = null);
    private sealed record ProviderCapabilityResponse(
        Guid ProviderId,
        string ProviderType,
        ProviderCapabilities DeclaredCapabilities,
        ProviderCapabilities VerifiedCapabilities,
        ProviderCapabilities UnavailableCapabilities,
        ProviderCapabilities UnverifiedCapabilities,
        IReadOnlyList<string> Notes)
    {
        public IReadOnlyList<string> DeclaredCapabilityNames =>
            ProviderPluginDescriptor.CapabilityNamesFor(DeclaredCapabilities);
        public IReadOnlyList<string> VerifiedCapabilityNames =>
            ProviderPluginDescriptor.CapabilityNamesFor(VerifiedCapabilities);
        public IReadOnlyList<string> UnavailableCapabilityNames =>
            ProviderPluginDescriptor.CapabilityNamesFor(UnavailableCapabilities);
        public IReadOnlyList<string> UnverifiedCapabilityNames =>
            ProviderPluginDescriptor.CapabilityNamesFor(UnverifiedCapabilities);
    }
    private sealed record ProviderModelResponse(
        string Id,
        string? Name,
        string? DisplayName,
        string? Description,
        int? ContextMaximum,
        IReadOnlyList<string>? SupportedReasoningEfforts,
        string? DefaultReasoningEffort,
        IReadOnlyList<string>? InputModalities,
        bool? IsDefault,
        IReadOnlyDictionary<string, string>? ReasoningEffortAliases,
        ModelMediaLimits? MediaLimits = null)
    {
        internal static ProviderModelResponse FromProviderModel(ProviderModel model) => FromProviderModel(model, "{}");

        internal static ProviderModelResponse FromProviderModel(ProviderModel model, string configurationJson) =>
            new(
                model.Id,
                model.Name,
                model.DisplayName,
                model.Description,
                model.ContextMaximum,
                model.SupportedReasoningEfforts,
                model.DefaultReasoningEffort,
                model.InputModalities,
                model.IsDefault,
                model.ReasoningEffortAliases,
                ModelMediaLimits.From(global::MediaLimits.Resolve(configurationJson, model.MediaLimits)));
    }
    private sealed record ModelMediaLimits(long ImageBytes, long VideoBytes, long AudioBytes, long SendableBytes, string Source)
    {
        internal static ModelMediaLimits From(EffectiveMediaLimits limits) => new(limits.ImageBytes, limits.VideoBytes, limits.AudioBytes, limits.AllowanceBytes, limits.Source);
    }
    // What the composer checks before an upload (docs/api.md#nodes); the server decides by content.
    private sealed record ComposerMediaLimits(long CeilingBytes, long FileBytes, long DefaultBytes, int MaxFiles, long TurnBytes, long PreviewBytes, IReadOnlyList<string> MediaTypes)
    {
        internal static readonly ComposerMediaLimits Current = new(AttachmentLimits.MediaCeilingBytes, AttachmentLimits.MaxFileBytes, global::MediaLimits.DefaultBytes,
            AttachmentLimits.MaxFilesPerTurn, AttachmentLimits.MaxTurnBytes, global::MediaLimits.PreviewBytes, global::MediaLimits.ModelMediaTypes);
    }
    private sealed record AgentResponse(Guid Id, Guid OwnerUserId, string Name, string SystemPrompt, int? StepLimit, string? Gender, int? BackgroundAfterSeconds, int SubagentNumber);

    private static readonly string BackgroundAfterError =
        $"The time after which commands move to the background must be omitted or null for never, or an integer from {ForegroundCommands.MinimumAfterSeconds} to {ForegroundCommands.MaximumAfterSeconds} seconds.";

    private static readonly string StepLimitError =
        $"Step limit must be omitted or null for unlimited, or an integer from {RunStepLimit.Minimum} to {RunStepLimit.Maximum}.";

    private static AgentResponse ReadAgentResponse(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetInt16(7));
    /// <summary>
    /// A conversation as every conversation endpoint returns it. <paramref name="ProjectId"/> names the
    /// coding project of a coding conversation (its <c>coding_conversations</c> row, from its creation or since the
    /// chat moved into the project, <see cref="ProjectFromConversation"/>) and is null for an ordinary conversation;
    /// the web lists it under Projects or Chats, and shows the coding tools or not, by it.
    /// <c>ParentConversationId</c> is the delegating conversation of a subagent child (its <c>team_members</c>
    /// row, fixed at creation) and null otherwise; the web shows a child only inside its parent.
    /// </summary>
    internal sealed record ConversationResponse(
        Guid Id, Guid OwnerUserId, Guid AgentId, string Title,
        Guid ProviderId, string ProviderName, string SelectedModel, string? ReasoningEffort, Guid? ProjectId,
        Guid? ParentConversationId,
        // When the conversation's newest turn started, else when it was created, and when it was created; only
        // GET /api/conversations and the create response set them (null there: created before schema 21, and for the first, no turn yet).
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        DateTime? LastActivityAt = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        DateTime? CreatedAt = null,
        // A multi-user conversation of a Cloak channel binding, whose channel chatter the web can show
        // (ChannelChatterEndpoints.ChatterConversationSql); read by every endpoint that returns a conversation.
        bool ChannelChatter = false,
        // The scheduled job whose own conversation this is, which the web opens as the job's run history; only
        // GET /api/conversations?ids= can name such a conversation.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? CronJobId = null,
        // The conversation this one was branched from (ConversationBranchService), while that one exists.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ConversationOrigin? BranchedFrom = null,
        // Where a chat stands when the chats have the person's own order (ListOrder), the highest first; only GET /api/conversations sets it.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        long? Position = null);

    /// <summary>Reads the ten conversation columns, in <see cref="ConversationResponse"/> order.</summary>
    internal static ConversationResponse ReadConversationResponse(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
        reader.GetGuid(4), reader.GetString(5), reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetGuid(8),
        reader.IsDBNull(9) ? null : reader.GetGuid(9));

    internal sealed record TurnResponse(MessageResponse Message, RunResponse Run);

    private sealed record ExecJobResponse(
        Guid Id, string Command, string Status, DateTime CreatedAt, DateTime? StartedAt,
        DateTime? CompletedAt, int? ExitCode, string? Error, long StdoutBytes, long StderrBytes,
        string? StdoutPath, string? StderrPath, string StdoutTail = "", string StderrTail = "",
        bool StdoutTruncated = false, bool StderrTruncated = false,
        ExecJobSchedulingPolicy.Scheduling? Scheduling = null,
        bool? StdoutTailAvailable = null, bool? StderrTailAvailable = null,
        string? StdoutTailError = null, string? StderrTailError = null,
        Guid? NodeId = null, string? NodeLabel = null);
}
