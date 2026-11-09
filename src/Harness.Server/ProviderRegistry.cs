using Npgsql;
using System.Text.Json;

internal static class ProviderTypes
{
    internal const string LlamaCpp = "llama.cpp";
    internal const string Vllm = "vllm";
    internal const string TensorFold = "tensorfold";
    internal const string Codex = "codex";
    internal const string ClaudeCode = "claude-code";
    internal const string OpenAiSpeechToText = "openai-speech-to-text";
    internal const string OpenAiTextToSpeech = "openai-text-to-speech";
    internal const string Automatic1111 = "automatic1111";
    internal const string StableAudioMusic = "stable-audio-music";
    internal const string StableAudioSoundEffects = "stable-audio-sound-effects";
}

internal sealed record ProviderConfig(
    Guid Id,
    // Null for a shared instance service; only codex and claude-code have an owner (ProviderScope).
    Guid? OwnerUserId,
    string Name,
    string Type,
    Uri? BaseUrl,
    string Model,
    TimeSpan RequestTimeout,
    bool Enabled,
    int DisplayOrder,
    int? EmbeddingDimensions = null,
    string ConfigurationJson = "{}",
    int EmbeddingSpaceGeneration = 0)
{
    internal const int MaxBaseUrlLength = 2_000;
    internal const int MaxModelLength = 500;

    /// <summary>The fixed union a consumer may resolve: a shared service, or its own native provider (spec 9.2.1).</summary>
    internal bool VisibleTo(Guid ownerUserId) => OwnerUserId is null || OwnerUserId == ownerUserId;

    internal static bool TryNormalize(
        string? name,
        string? type,
        string? baseUrlValue,
        string? model,
        int requestTimeoutSeconds,
        bool enabled,
        int displayOrder,
        int? embeddingDimensions,
        ProviderPluginDescriptor descriptor,
        out ProviderConfigInput? input,
        out string? error,
        ProviderUseFor? currentUseFor = null)
    {
        var supportsBaseUrl = descriptor.ConfigurationFields.Any(field =>
            field.Projection == ProviderConfigurationProjection.BaseUrl);
        var supportsEmbeddingDimensions = descriptor.ConfigurationFields.Any(field =>
            field.Projection == ProviderConfigurationProjection.EmbeddingDimensions);
        if (baseUrlValue is not null && !supportsBaseUrl
            || embeddingDimensions is not null && !supportsEmbeddingDimensions)
        {
            input = null;
            error = "The supplied legacy provider configuration is not supported by this plugin.";
            return false;
        }
        return TryNormalize(
            name, type, model, requestTimeoutSeconds, enabled, displayOrder,
            ProviderConfiguration.LegacyConfiguration(descriptor, baseUrlValue, embeddingDimensions),
            descriptor, out input, out error, currentUseFor);
    }

    internal static bool TryNormalize(
        string? name,
        string? type,
        string? model,
        int requestTimeoutSeconds,
        bool enabled,
        int displayOrder,
        JsonElement? configuration,
        ProviderPluginDescriptor descriptor,
        out ProviderConfigInput? input,
        out string? error,
        ProviderUseFor? currentUseFor = null)
    {
        if (!string.Equals(type, descriptor.Type, StringComparison.Ordinal))
        {
            input = null; error = "Provider type does not match the selected plugin."; return false;
        }
        var cleanName = name?.Trim();
        if (string.IsNullOrEmpty(cleanName) || !TextBounds.IsPersistable(cleanName) || cleanName.Length > 100)
        {
            input = null; error = "Name must contain 1 to 100 characters after trimming."; return false;
        }
        var cleanModel = model?.Trim();
        if (string.IsNullOrEmpty(cleanModel) || !TextBounds.IsPersistable(cleanModel) || cleanModel.Length > MaxModelLength)
        {
            input = null; error = "Model must contain 1 to 500 characters after trimming."; return false;
        }
        if (requestTimeoutSeconds is < 1 or > HarnessProviderLimits.MaxRequestTimeoutSeconds)
        {
            input = null; error = $"Request timeout seconds must be from 1 to {HarnessProviderLimits.MaxRequestTimeoutSeconds}."; return false;
        }
        if (displayOrder < 0)
        {
            input = null; error = "Display order must be non-negative."; return false;
        }
        if (!ProviderConfiguration.TryNormalize(
                descriptor, configuration, out var providerConfiguration, out error, currentUseFor))
        {
            input = null;
            return false;
        }
        input = new(
            cleanName, type!, providerConfiguration!.BaseUrl?.AbsoluteUri, cleanModel,
            requestTimeoutSeconds, enabled, displayOrder,
            providerConfiguration.EmbeddingDimensions, providerConfiguration.Json, providerConfiguration.UseFor);
        error = null;
        return true;
    }

    internal static bool TryNormalizeBaseUrl(string? value, out Uri? normalized)
    {
        normalized = null;
        var cleanValue = value?.Trim();
        if (string.IsNullOrEmpty(cleanValue)
            || !TextBounds.IsPersistable(cleanValue) || cleanValue.Length > MaxBaseUrlLength
            || !Uri.TryCreate(cleanValue, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || !string.IsNullOrEmpty(parsed.UserInfo)) return false;
        if (!parsed.AbsolutePath.EndsWith('/'))
            parsed = new UriBuilder(parsed) { Path = parsed.AbsolutePath + "/" }.Uri;
        if (parsed.AbsoluteUri.Length > MaxBaseUrlLength) return false;
        normalized = parsed;
        return true;
    }

    internal Uri RequireBaseUrl()
    {
        return BaseUrl ?? throw new InvalidOperationException(
            $"Provider type '{Type}' does not have a configured base URL.");
    }

    internal JsonElement Configuration => ProviderConfiguration.Parse(ConfigurationJson);

    /// <summary>The Use for setting; judge a purpose with <see cref="ProviderPluginDescriptor.Supports(ProviderPurpose, ProviderUseFor)"/>.</summary>
    internal ProviderUseFor UseFor => ProviderUsage.Read(ConfigurationJson);

    internal static ProviderConfig Read(NpgsqlDataReader reader, int offset = 0) => new(
        reader.GetGuid(offset), reader.IsDBNull(offset + 1) ? null : reader.GetGuid(offset + 1), reader.GetString(offset + 2),
        reader.GetString(offset + 3), reader.IsDBNull(offset + 4) ? null : new Uri(reader.GetString(offset + 4)), reader.GetString(offset + 5),
        TimeSpan.FromSeconds(reader.GetInt32(offset + 6)), reader.GetBoolean(offset + 7), reader.GetInt32(offset + 8),
        reader.IsDBNull(offset + 9) ? null : reader.GetInt32(offset + 9),
        reader.GetString(offset + 10),
        // Only registry reads that can feed embedding index fingerprints select the
        // served-space generation; other provider projections (chat routes, context
        // estimates) continue positionally after configuration and never fingerprint.
        reader.FieldCount > offset + 11 && reader.GetName(offset + 11) == "embedding_space_generation"
            ? reader.GetInt32(offset + 11) : 0);
}

internal sealed record ProviderConfigInput(
    string Name, string Type, string? BaseUrl, string Model,
    int RequestTimeoutSeconds, bool Enabled, int DisplayOrder, int? EmbeddingDimensions,
    string ConfigurationJson, ProviderUseFor UseFor = ProviderUseFor.Both);

internal interface IProviderRegistryReader
{
    Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken);
    Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken);
    Task<ProviderConfig?> GetInstanceDefaultChatAsync(CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
    Task<ProviderConfig?> GetDefaultGoalLedgerAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
    Task<ProviderConfig?> GetDefaultSkillLearningAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
    Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken);
    Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        GetDefaultCompactionAsync(ownerUserId, cancellationToken);
    Task<ProviderConfig?> GetDefaultEmbeddingAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        Task.FromResult<ProviderConfig?>(null);
    Task<ProviderConfig?> GetDefaultSpeechToTextAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
    Task<ProviderConfig?> GetDefaultTextToSpeechAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
    Task<ProviderConfig?> GetDefaultImageGenerationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
    Task<ProviderConfig?> GetDefaultMusicGenerationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
    Task<ProviderConfig?> GetDefaultSoundEffectGenerationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
    /// <summary>The instance reranker (active memory's relevance gate); null when none is configured.</summary>
    Task<ProviderConfig?> GetDefaultRerankingAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);

    /// <summary>The instance's Feedback curation provider; null when none is set (then no curation runs).</summary>
    Task<ProviderConfig?> GetDefaultFeedbackCurationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(null);
}

internal sealed class ProviderRegistryStore(IConfiguration configuration) : IProviderRegistryReader
{
    private const string DefaultCompactionSelector = "d.effective_compaction_provider_id";
    private const string DefaultSkillLearningSelector = "d.default_skill_learning_provider_id";
    private const string DefaultGoalLedgerSelector = "d.default_goal_ledger_provider_id";
    private const string DefaultEmbeddingSelector = "d.default_embedding_provider_id";
    private const string DefaultMemoryCuratorSelector = "d.effective_memory_curator_provider_id";
    private const string DefaultSpeechToTextSelector = "d.default_speech_to_text_provider_id";
    private const string DefaultTextToSpeechSelector = "d.default_text_to_speech_provider_id";
    private const string DefaultImageGenerationSelector = "d.default_image_generation_provider_id";
    private const string DefaultMusicGenerationSelector = "d.default_music_generation_provider_id";
    private const string DefaultSoundEffectGenerationSelector = "d.default_sound_effect_generation_provider_id";
    private const string DefaultRerankingSelector = "d.default_reranking_provider_id";
    private const string DefaultFeedbackCurationSelector = "d.default_feedback_curation_provider_id";

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    public async Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, owner_user_id, name, type, base_url, model, request_timeout_seconds,
                   enabled, display_order, embedding_dimensions, configuration::text, embedding_space_generation
            FROM providers WHERE id = @id AND (owner_user_id IS NULL OR owner_user_id = @owner_user_id);
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    /// <summary>The owner's private preference if it has one, otherwise the instance default. A disabled choice is returned as it is: its consumers report it unavailable.</summary>
    public async Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions,
                   p.configuration::text, p.embedding_space_generation
            FROM providers p
            WHERE p.id = harness_effective_chat_provider(@owner_user_id)
              AND (p.owner_user_id IS NULL OR p.owner_user_id = @owner_user_id);
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    public async Task<ProviderConfig?> GetInstanceDefaultChatAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions,
                   p.configuration::text, p.embedding_space_generation
            FROM provider_defaults d
            INNER JOIN providers p ON p.id = d.default_chat_provider_id AND p.owner_user_id IS NULL
            WHERE d.owner_user_id IS NULL;
            """;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    public Task<ProviderConfig?> GetDefaultCompactionAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultCompactionSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultSkillLearningAsync(Guid ownerUserId, CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultSkillLearningSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultGoalLedgerAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultGoalLedgerSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultEmbeddingAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultEmbeddingSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultMemoryCuratorSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultSpeechToTextAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultSpeechToTextSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultTextToSpeechAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultTextToSpeechSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultImageGenerationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultImageGenerationSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultMusicGenerationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultMusicGenerationSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultSoundEffectGenerationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultSoundEffectGenerationSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultRerankingAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultRerankingSelector, ownerUserId, cancellationToken);

    public Task<ProviderConfig?> GetDefaultFeedbackCurationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultFeedbackCurationSelector, ownerUserId, cancellationToken);

    private async Task<ProviderConfig?> GetDefaultAsync(
        string providerIdSelector,
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        var sql = $$"""
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions,
                   p.configuration::text, p.embedding_space_generation
            FROM provider_defaults d
            INNER JOIN providers p
                ON p.id = {{providerIdSelector}}
               AND p.owner_user_id IS NULL
            WHERE d.owner_user_id IS NULL;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    /// <summary>
    /// The one import of the deployment's provider configuration, into shared instance rows, from the migration job
    /// (spec 8.3). A section's flag stays set however often the migration runs, so an operator's later edit or removal
    /// survives; new accounts are never involved.
    /// </summary>
    internal static async Task ImportInstanceConfigurationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        await ImportConfiguredServicesAsync(connection, transaction, configuration, cancellationToken);
        await BackfillLegacySnapshotsAsync(connection, transaction, cancellationToken);
    }

    internal static async Task ImportConfiguredServicesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        LlamaCppSettings? chat = null;
        if (HasCompleteConfiguration(configuration, "LlamaCpp"))
        {
            chat = LlamaCppSettings.FromConfiguration(configuration);
            const string chatSql = """
                WITH pending AS (
                    SELECT 1 FROM provider_registry_imports WHERE NOT chat_imported
                ), inserted AS (
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order, embedding_dimensions,
                        configuration)
                    SELECT gen_random_uuid(), NULL, 'Default llama.cpp', 'llama.cpp',
                           @base_url, @model, @timeout, TRUE,
                           (SELECT count(*)::integer FROM providers p WHERE p.owner_user_id IS NULL),
                           NULL, jsonb_build_object('baseUrl', @base_url)
                    FROM pending
                    RETURNING id
                ), defaults AS (
                    UPDATE provider_defaults d SET default_chat_provider_id=COALESCE(d.default_chat_provider_id, p.id)
                    FROM inserted p WHERE d.owner_user_id IS NULL
                )
                UPDATE provider_registry_imports
                SET chat_imported=TRUE, imported_at=clock_timestamp()
                WHERE EXISTS (SELECT 1 FROM inserted);
                """;
            await using var chatCommand = new NpgsqlCommand(chatSql, connection, transaction);
            chatCommand.Parameters.AddWithValue("base_url", chat.BaseUrl.AbsoluteUri);
            chatCommand.Parameters.AddWithValue("model", chat.Model);
            chatCommand.Parameters.AddWithValue("timeout", (int)chat.RequestTimeout.TotalSeconds);
            await chatCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        CompactionSettings? compaction = null;
        if (HasCompleteConfiguration(configuration, "Compaction"))
            compaction = CompactionSettings.FromConfiguration(configuration);
        else if (chat is not null)
            compaction = new CompactionSettings(chat.BaseUrl, chat.Model, chat.RequestTimeout);
        if (compaction is not null)
            await ImportTextServiceAsync(connection, transaction, "compaction_imported", "default_compaction_provider_id",
                "Compaction llama.cpp", "llama.cpp", compaction.BaseUrl, compaction.Model, compaction.RequestTimeout, cancellationToken);

        var goalLedger = GoalLedgerProviderBootstrapSettings.TryFromConfiguration(configuration);
        if (goalLedger is not null)
            await ImportTextServiceAsync(connection, transaction, "goal_ledger_imported", "default_goal_ledger_provider_id",
                "Goal ledger observer", goalLedger.ProviderType, goalLedger.BaseUrl, goalLedger.Model, goalLedger.RequestTimeout, cancellationToken);

        if (HasCompleteEmbeddingConfiguration(configuration))
        {
            var embedding = EmbeddingSettings.FromConfiguration(configuration);
            const string embeddingSql = """
                WITH pending AS (
                    SELECT d.default_chat_provider_id, d.default_compaction_provider_id
                    FROM provider_registry_imports i
                    JOIN provider_defaults d ON d.owner_user_id IS NULL
                    WHERE NOT i.embedding_imported AND d.default_embedding_provider_id IS NULL
                ), reusable AS (
                    SELECT candidate.id
                    FROM pending o
                    JOIN LATERAL (
                        SELECT p.id
                        FROM providers p
                        WHERE p.owner_user_id IS NULL
                          AND p.id IN (o.default_chat_provider_id, o.default_compaction_provider_id)
                          AND p.enabled
                          AND p.type IN ('llama.cpp', 'vllm')
                          AND p.base_url = @base_url
                          AND p.model = @model
                          AND p.request_timeout_seconds = @timeout
                          AND (p.embedding_dimensions IS NULL OR p.embedding_dimensions = @dimensions)
                        ORDER BY CASE WHEN p.id = o.default_chat_provider_id THEN 0 ELSE 1 END, p.id
                        LIMIT 1
                    ) candidate ON TRUE
                ), reusable_update AS (
                    -- The reused row is a chat or compaction default, so it now serves both (ProviderUsage).
                    UPDATE providers p
                    SET embedding_dimensions = @dimensions,
                        configuration = p.configuration ||
                            jsonb_build_object('embeddingDimensions', @dimensions, 'useFor', 'both')
                    FROM reusable r
                    WHERE p.id = r.id
                    RETURNING p.id
                ), embedding_insert AS (
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order, embedding_dimensions,
                        configuration)
                    SELECT gen_random_uuid(), NULL, 'Default embeddings', 'llama.cpp', @base_url, @model,
                           @timeout, TRUE,
                           (SELECT count(*)::integer FROM providers p WHERE p.owner_user_id IS NULL),
                           @dimensions, jsonb_build_object(
                               'baseUrl', @base_url,
                               'embeddingDimensions', @dimensions)
                    FROM pending
                    WHERE NOT EXISTS (SELECT 1 FROM reusable)
                    RETURNING id
                ), selected AS (
                    SELECT id FROM reusable
                    UNION ALL
                    SELECT id FROM embedding_insert
                ), defaults AS (
                    UPDATE provider_defaults d
                    SET default_embedding_provider_id = e.id
                    FROM selected e
                    WHERE d.owner_user_id IS NULL
                )
                UPDATE provider_registry_imports
                SET embedding_imported=TRUE, imported_at=clock_timestamp()
                WHERE EXISTS (SELECT 1 FROM selected);
                """;
            await using var embeddingCommand = new NpgsqlCommand(embeddingSql, connection, transaction);
            embeddingCommand.Parameters.AddWithValue("base_url", embedding.BaseUrl.AbsoluteUri);
            embeddingCommand.Parameters.AddWithValue("model", embedding.Model);
            embeddingCommand.Parameters.AddWithValue("timeout", (int)embedding.RequestTimeout.TotalSeconds);
            embeddingCommand.Parameters.AddWithValue("dimensions", embedding.Dimensions);
            await embeddingCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        // Last, so it settles the rows just imported too. Data only: the serving code treats a row without it as Both.
        await using var useFor = new NpgsqlCommand(ProviderUsage.BackfillSql, connection, transaction);
        useFor.Parameters.AddWithValue("types", ProviderUsage.SettingTypes);
        await useFor.ExecuteNonQueryAsync(cancellationToken);
    }

    // A section configured on one endpoint reuses a shared row with the same settings instead of adding a copy, but only
    // one whose Use for serves conversations (ProviderUsage): an Embeddings or Reranking row on that endpoint is not one.
    private static async Task ImportTextServiceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string flag, string column, string name, string type,
        Uri baseUrl, string model, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH pending AS (
                SELECT 1 FROM provider_registry_imports WHERE NOT {flag}
            ), reusable AS (
                SELECT p.id FROM providers p, pending
                WHERE p.owner_user_id IS NULL AND p.enabled AND p.type=@type
                  AND p.base_url=@base_url AND p.model=@model AND p.request_timeout_seconds=@timeout
                  AND {ProviderUsage.ServesConversationsSql("p")}
                ORDER BY p.display_order, p.id
                LIMIT 1
            ), inserted AS (
                INSERT INTO providers (
                    id, owner_user_id, name, type, base_url, model,
                    request_timeout_seconds, enabled, display_order, embedding_dimensions,
                    configuration)
                SELECT gen_random_uuid(), NULL, @name, @type,
                       @base_url, @model, @timeout, TRUE,
                       (SELECT count(*)::integer FROM providers p WHERE p.owner_user_id IS NULL),
                       NULL, jsonb_build_object('baseUrl', @base_url)
                FROM pending
                WHERE NOT EXISTS (SELECT 1 FROM reusable)
                RETURNING id
            ), selected AS (
                SELECT id FROM reusable
                UNION ALL
                SELECT id FROM inserted
            ), defaults AS (
                UPDATE provider_defaults d SET {column}=COALESCE(d.{column}, p.id)
                FROM selected p WHERE d.owner_user_id IS NULL
            )
            UPDATE provider_registry_imports
            SET {flag}=TRUE, imported_at=clock_timestamp()
            WHERE EXISTS (SELECT 1 FROM selected);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("type", type);
        command.Parameters.AddWithValue("base_url", baseUrl.AbsoluteUri);
        command.Parameters.AddWithValue("model", model);
        command.Parameters.AddWithValue("timeout", (int)timeout.TotalSeconds);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BackfillLegacySnapshotsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        const string backfillSql = """
            DROP TRIGGER IF EXISTS conversation_compactions_success_immutable
                ON conversation_compactions;

            UPDATE conversations c
            SET provider_id = harness_effective_chat_provider(c.owner_user_id)
            WHERE c.provider_id IS NULL;

            UPDATE conversations c
            SET selected_model = p.model
            FROM providers p
            WHERE p.id = c.provider_id
              AND c.selected_model IS NULL;

            UPDATE runs r
            SET provider_id = p.id,
                provider_name = p.name,
                provider_type = p.type,
                provider_base_url = p.base_url,
                provider_model = p.model,
                provider_configuration = p.configuration,
                provider_request_timeout_seconds = p.request_timeout_seconds
            FROM conversations c
            INNER JOIN providers p
                ON p.id = c.provider_id
            WHERE r.conversation_id = c.id
              AND r.owner_user_id = c.owner_user_id
              AND (r.provider_id IS NULL
                   OR r.provider_name IS NULL
                   OR r.provider_type IS NULL
                   OR r.provider_model IS NULL
                   OR r.provider_request_timeout_seconds IS NULL);

            UPDATE conversation_compactions cc
            SET provider_id = p.id,
                provider_name = p.name,
                provider_type = p.type,
                provider_base_url = p.base_url,
                provider_model = cc.model,
                provider_configuration = p.configuration,
                provider_request_timeout_seconds = p.request_timeout_seconds
            FROM provider_defaults d
            INNER JOIN providers p
                ON p.id = d.effective_compaction_provider_id
            WHERE d.owner_user_id IS NULL
              AND (cc.provider_id IS NULL
                   OR cc.provider_name IS NULL
                   OR cc.provider_type IS NULL
                   OR cc.provider_model IS NULL
                   OR cc.provider_request_timeout_seconds IS NULL);

            -- Pre-plugin snapshots only carried a transport URL. Reconstruct their
            -- configuration from that snapshot, never from today's provider/default:
            -- the original registry entry may have changed or been deleted.
            UPDATE runs
            SET provider_configuration = CASE
                WHEN provider_base_url IS NULL THEN '{}'::jsonb
                ELSE jsonb_build_object('baseUrl', provider_base_url)
                END
            WHERE provider_configuration IS NULL
               OR (provider_configuration = '{}'::jsonb AND provider_base_url IS NOT NULL);

            UPDATE conversation_compactions
            SET provider_configuration = CASE
                WHEN provider_base_url IS NULL THEN '{}'::jsonb
                ELSE jsonb_build_object('baseUrl', provider_base_url)
                END
            WHERE provider_configuration IS NULL
               OR (provider_configuration = '{}'::jsonb AND provider_base_url IS NOT NULL);

            CREATE TRIGGER conversation_compactions_success_immutable
                BEFORE UPDATE OR DELETE ON conversation_compactions
                FOR EACH ROW
                EXECUTE FUNCTION harness_reject_successful_compaction_mutation();
            """;
        await using (var backfill = new NpgsqlCommand(backfillSql, connection, transaction))
        {
            await backfill.ExecuteNonQueryAsync(cancellationToken);
        }

        const string constraintsSql = """
            ALTER TABLE runs VALIDATE CONSTRAINT runs_provider_snapshot_check;
            ALTER TABLE conversation_compactions
                VALIDATE CONSTRAINT conversation_compactions_provider_snapshot_check;
            ALTER TABLE runs ALTER COLUMN provider_base_url DROP NOT NULL;
            ALTER TABLE conversation_compactions ALTER COLUMN provider_base_url DROP NOT NULL;

            -- An account with no usable default is a valid state, so accounts play no part:
            -- harden legacy nullable columns once every existing row was backfilled.
            DO $migration$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM conversations
                    WHERE provider_id IS NULL OR selected_model IS NULL
                ) AND NOT EXISTS (
                    SELECT 1 FROM runs
                    WHERE provider_id IS NULL OR provider_name IS NULL
                       OR provider_type IS NULL OR provider_model IS NULL
                       OR provider_configuration IS NULL
                       OR provider_request_timeout_seconds IS NULL
                ) AND NOT EXISTS (
                    SELECT 1 FROM conversation_compactions
                    WHERE provider_id IS NULL OR provider_name IS NULL
                       OR provider_type IS NULL OR provider_model IS NULL
                       OR provider_configuration IS NULL
                       OR provider_request_timeout_seconds IS NULL
                ) THEN
                    ALTER TABLE conversations ALTER COLUMN provider_id SET NOT NULL;
                    ALTER TABLE conversations ALTER COLUMN selected_model SET NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_id SET NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_name SET NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_type SET NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_model SET NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_configuration SET NOT NULL;
                    ALTER TABLE runs ALTER COLUMN provider_request_timeout_seconds SET NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_id SET NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_name SET NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_type SET NOT NULL;
                    ALTER TABLE conversation_compactions ALTER COLUMN provider_model SET NOT NULL;
                    ALTER TABLE conversation_compactions
                        ALTER COLUMN provider_configuration SET NOT NULL;
                    ALTER TABLE conversation_compactions
                        ALTER COLUMN provider_request_timeout_seconds SET NOT NULL;
                END IF;
            END
            $migration$;
            """;
        await using var constraints = new NpgsqlCommand(constraintsSql, connection, transaction);
        await constraints.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool HasCompleteConfiguration(IConfiguration configuration, string section) =>
        !string.IsNullOrWhiteSpace(configuration[$"{section}:BaseUrl"])
        && !string.IsNullOrWhiteSpace(configuration[$"{section}:Model"])
        && !string.IsNullOrWhiteSpace(configuration[$"{section}:RequestTimeoutSeconds"]);

    private static bool HasCompleteEmbeddingConfiguration(IConfiguration configuration) =>
        HasCompleteConfiguration(configuration, "Embeddings")
        && !string.IsNullOrWhiteSpace(configuration["Embeddings:Dimensions"]);
}
