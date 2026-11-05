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
}

internal sealed record ProviderConfig(
    Guid Id,
    Guid OwnerUserId,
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
        out string? error)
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
            descriptor, out input, out error);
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
        out string? error)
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
                descriptor, configuration, out var providerConfiguration, out error))
        {
            input = null;
            return false;
        }
        input = new(
            cleanName, type!, providerConfiguration!.BaseUrl?.AbsoluteUri, cleanModel,
            requestTimeoutSeconds, enabled, displayOrder,
            providerConfiguration.EmbeddingDimensions, providerConfiguration.Json);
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

    internal static ProviderConfig Read(NpgsqlDataReader reader, int offset = 0) => new(
        reader.GetGuid(offset), reader.GetGuid(offset + 1), reader.GetString(offset + 2),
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
    string ConfigurationJson);

internal interface IProviderRegistryReader
{
    Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken);
    Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken);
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
}

internal sealed class ProviderRegistryStore(IConfiguration configuration) : IProviderRegistryReader
{
    private const string DefaultChatSelector = "d.default_chat_provider_id";
    private const string DefaultCompactionSelector =
        "COALESCE(d.default_compaction_provider_id, d.default_chat_provider_id)";
    private const string DefaultSkillLearningSelector = "d.default_skill_learning_provider_id";
    private const string DefaultGoalLedgerSelector = "d.default_goal_ledger_provider_id";
    private const string DefaultEmbeddingSelector = "d.default_embedding_provider_id";
    private const string DefaultMemoryCuratorSelector =
        "COALESCE(d.default_memory_curator_provider_id, "
        + "d.default_compaction_provider_id, d.default_chat_provider_id)";
    private const string DefaultSpeechToTextSelector = "d.default_speech_to_text_provider_id";
    private const string DefaultTextToSpeechSelector = "d.default_text_to_speech_provider_id";
    private const string DefaultImageGenerationSelector = "d.default_image_generation_provider_id";

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, owner_user_id, name, type, base_url, model, request_timeout_seconds,
                   enabled, display_order, embedding_dimensions, configuration::text, embedding_space_generation
            FROM providers WHERE id = @id AND owner_user_id = @owner_user_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    internal Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultChatSelector, ownerUserId, cancellationToken);

    internal Task<ProviderConfig?> GetDefaultCompactionAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultCompactionSelector, ownerUserId, cancellationToken);

    internal Task<ProviderConfig?> GetDefaultSkillLearningAsync(Guid ownerUserId, CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultSkillLearningSelector, ownerUserId, cancellationToken);

    internal Task<ProviderConfig?> GetDefaultGoalLedgerAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultGoalLedgerSelector, ownerUserId, cancellationToken);

    internal Task<ProviderConfig?> GetDefaultEmbeddingAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultEmbeddingSelector, ownerUserId, cancellationToken);

    internal Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultMemoryCuratorSelector, ownerUserId, cancellationToken);

    internal Task<ProviderConfig?> GetDefaultSpeechToTextAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultSpeechToTextSelector, ownerUserId, cancellationToken);

    internal Task<ProviderConfig?> GetDefaultTextToSpeechAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultTextToSpeechSelector, ownerUserId, cancellationToken);

    internal Task<ProviderConfig?> GetDefaultImageGenerationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
        => GetDefaultAsync(DefaultImageGenerationSelector, ownerUserId, cancellationToken);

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
               AND p.owner_user_id = d.owner_user_id
            WHERE d.owner_user_id = @owner_user_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    Task<ProviderConfig?> IProviderRegistryReader.GetAsync(
        Guid ownerUserId,
        Guid providerId,
        CancellationToken cancellationToken) => GetAsync(ownerUserId, providerId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultChatAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultChatAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultCompactionAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultCompactionAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultSkillLearningAsync(Guid ownerUserId, CancellationToken cancellationToken)
        => GetDefaultSkillLearningAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultGoalLedgerAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultGoalLedgerAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultMemoryCuratorAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultMemoryCuratorAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultSpeechToTextAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultSpeechToTextAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultTextToSpeechAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultTextToSpeechAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultImageGenerationAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultImageGenerationAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultEmbeddingAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultEmbeddingAsync(ownerUserId, cancellationToken);

    internal static async Task BootstrapAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        const string initializeImportsSql = """
            INSERT INTO provider_registry_imports (
                owner_user_id, chat_imported, goal_ledger_imported,
                compaction_imported, embedding_imported)
            SELECT id, FALSE, FALSE, FALSE, FALSE FROM users
            ON CONFLICT (owner_user_id) DO NOTHING;
            """;
        await using (var initializeImports = new NpgsqlCommand(
                         initializeImportsSql, connection, transaction))
        {
            await initializeImports.ExecuteNonQueryAsync(cancellationToken);
        }

        LlamaCppSettings? chat = null;
        if (HasCompleteConfiguration(configuration, "LlamaCpp"))
        {
            chat = LlamaCppSettings.FromConfiguration(configuration);
            const string chatSql = """
                WITH owners AS (
                    SELECT u.id
                    FROM users u
                    INNER JOIN provider_registry_imports i ON i.owner_user_id = u.id
                    WHERE NOT i.chat_imported
                ), inserted AS (
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order, embedding_dimensions,
                        configuration)
                    SELECT gen_random_uuid(), o.id, 'Default llama.cpp', 'llama.cpp',
                           @base_url, @model, @timeout, TRUE,
                           (SELECT count(*)::integer FROM providers p WHERE p.owner_user_id = o.id),
                           NULL, jsonb_build_object('baseUrl', @base_url)
                    FROM owners o
                    RETURNING id, owner_user_id
                ), defaults AS (
                    INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id)
                    SELECT owner_user_id, id FROM inserted
                    ON CONFLICT (owner_user_id) DO NOTHING
                )
                UPDATE provider_registry_imports i
                SET chat_imported=TRUE, imported_at=clock_timestamp()
                FROM inserted p
                WHERE i.owner_user_id=p.owner_user_id;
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
        {
            const string compactionSql = """
                WITH owners AS (
                    SELECT u.id
                    FROM users u
                    INNER JOIN provider_registry_imports i ON i.owner_user_id = u.id
                    INNER JOIN provider_defaults d ON d.owner_user_id = u.id
                    WHERE NOT i.compaction_imported
                ), reusable AS (
                    SELECT o.id AS owner_user_id, candidate.id
                    FROM owners o
                    JOIN LATERAL (
                        SELECT p.id
                        FROM providers p
                        WHERE p.owner_user_id=o.id AND p.enabled AND p.type='llama.cpp'
                          AND p.base_url=@base_url AND p.model=@model
                          AND p.request_timeout_seconds=@timeout
                        ORDER BY p.display_order, p.id
                        LIMIT 1
                    ) candidate ON TRUE
                ), inserted AS (
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order, embedding_dimensions,
                        configuration)
                    SELECT gen_random_uuid(), o.id, 'Compaction llama.cpp', 'llama.cpp',
                           @base_url, @model, @timeout, TRUE,
                           (SELECT count(*)::integer FROM providers p WHERE p.owner_user_id=o.id),
                           NULL, jsonb_build_object('baseUrl', @base_url)
                    FROM owners o
                    WHERE NOT EXISTS (SELECT 1 FROM reusable r WHERE r.owner_user_id=o.id)
                    RETURNING id, owner_user_id
                ), selected AS (
                    SELECT id, owner_user_id FROM reusable
                    UNION ALL
                    SELECT id, owner_user_id FROM inserted
                ), defaults AS (
                    UPDATE provider_defaults d
                    SET default_compaction_provider_id=COALESCE(d.default_compaction_provider_id, p.id)
                    FROM selected p
                    WHERE d.owner_user_id=p.owner_user_id
                )
                UPDATE provider_registry_imports i
                SET compaction_imported=TRUE, imported_at=clock_timestamp()
                FROM selected p
                WHERE i.owner_user_id=p.owner_user_id;
                """;
            await using var compactionCommand = new NpgsqlCommand(
                compactionSql, connection, transaction);
            compactionCommand.Parameters.AddWithValue("base_url", compaction.BaseUrl.AbsoluteUri);
            compactionCommand.Parameters.AddWithValue("model", compaction.Model);
            compactionCommand.Parameters.AddWithValue(
                "timeout", (int)compaction.RequestTimeout.TotalSeconds);
            await compactionCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var goalLedger = GoalLedgerProviderBootstrapSettings.TryFromConfiguration(configuration);
        if (goalLedger is not null)
        {
            const string goalLedgerSql = """
                WITH owners AS (
                    SELECT u.id
                    FROM users u
                    INNER JOIN provider_registry_imports i ON i.owner_user_id = u.id
                    INNER JOIN provider_defaults d ON d.owner_user_id = u.id
                    WHERE NOT i.goal_ledger_imported
                ), reusable AS (
                    SELECT o.id AS owner_user_id, candidate.id
                    FROM owners o
                    JOIN LATERAL (
                        SELECT p.id
                        FROM providers p
                        WHERE p.owner_user_id=o.id AND p.enabled AND p.type=@type
                          AND p.base_url=@base_url AND p.model=@model
                          AND p.request_timeout_seconds=@timeout
                        ORDER BY p.display_order, p.id
                        LIMIT 1
                    ) candidate ON TRUE
                ), inserted AS (
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order,
                        embedding_dimensions, configuration)
                    SELECT gen_random_uuid(), o.id, 'Goal ledger observer', @type,
                           @base_url, @model, @timeout, TRUE,
                           (SELECT count(*)::integer FROM providers p WHERE p.owner_user_id=o.id),
                           NULL, jsonb_build_object('baseUrl', @base_url)
                    FROM owners o
                    WHERE NOT EXISTS (SELECT 1 FROM reusable r WHERE r.owner_user_id=o.id)
                    RETURNING id, owner_user_id
                ), selected AS (
                    SELECT id, owner_user_id FROM reusable
                    UNION ALL
                    SELECT id, owner_user_id FROM inserted
                ), defaults AS (
                    UPDATE provider_defaults d
                    SET default_goal_ledger_provider_id=
                        COALESCE(d.default_goal_ledger_provider_id, p.id)
                    FROM selected p
                    WHERE d.owner_user_id=p.owner_user_id
                )
                UPDATE provider_registry_imports i
                SET goal_ledger_imported=TRUE, imported_at=clock_timestamp()
                FROM selected p
                WHERE i.owner_user_id=p.owner_user_id;
                """;
            await using var goalLedgerCommand = new NpgsqlCommand(
                goalLedgerSql, connection, transaction);
            goalLedgerCommand.Parameters.AddWithValue("type", goalLedger.ProviderType);
            goalLedgerCommand.Parameters.AddWithValue("base_url", goalLedger.BaseUrl.AbsoluteUri);
            goalLedgerCommand.Parameters.AddWithValue("model", goalLedger.Model);
            goalLedgerCommand.Parameters.AddWithValue(
                "timeout", (int)goalLedger.RequestTimeout.TotalSeconds);
            await goalLedgerCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (HasCompleteEmbeddingConfiguration(configuration))
        {
            var embedding = EmbeddingSettings.FromConfiguration(configuration);
            const string embeddingSql = """
                WITH owners AS (
                    SELECT u.id
                    FROM users u
                    INNER JOIN provider_registry_imports i ON i.owner_user_id = u.id
                    INNER JOIN provider_defaults d ON d.owner_user_id = u.id
                    WHERE NOT i.embedding_imported
                      AND d.default_embedding_provider_id IS NULL
                ), reusable AS (
                    SELECT o.id AS owner_user_id, candidate.id
                    FROM owners o
                    JOIN provider_defaults d ON d.owner_user_id = o.id
                    JOIN LATERAL (
                        SELECT p.id
                        FROM providers p
                        WHERE p.owner_user_id = o.id
                          AND p.id IN (d.default_chat_provider_id, d.default_compaction_provider_id)
                          AND p.enabled
                          AND p.type IN ('llama.cpp', 'vllm')
                          AND p.base_url = @base_url
                          AND p.model = @model
                          AND p.request_timeout_seconds = @timeout
                          AND (p.embedding_dimensions IS NULL OR p.embedding_dimensions = @dimensions)
                        ORDER BY CASE WHEN p.id = d.default_chat_provider_id THEN 0 ELSE 1 END, p.id
                        LIMIT 1
                    ) candidate ON TRUE
                ), reusable_update AS (
                    UPDATE providers p
                    SET embedding_dimensions = @dimensions,
                        configuration = p.configuration ||
                            jsonb_build_object('embeddingDimensions', @dimensions)
                    FROM reusable r
                    WHERE p.id = r.id
                      AND p.owner_user_id = r.owner_user_id
                      AND p.embedding_dimensions IS NULL
                    RETURNING p.id
                ), embedding_insert AS (
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order, embedding_dimensions,
                        configuration)
                    SELECT gen_random_uuid(), o.id, 'Default embeddings', 'llama.cpp', @base_url, @model,
                           @timeout, TRUE,
                           (SELECT count(*)::integer FROM providers p WHERE p.owner_user_id = o.id),
                           @dimensions, jsonb_build_object(
                               'baseUrl', @base_url,
                               'embeddingDimensions', @dimensions)
                    FROM owners o
                    WHERE NOT EXISTS (SELECT 1 FROM reusable r WHERE r.owner_user_id = o.id)
                    RETURNING id, owner_user_id
                ), selected AS (
                    SELECT id, owner_user_id FROM reusable
                    UNION ALL
                    SELECT id, owner_user_id FROM embedding_insert
                ), defaults AS (
                    UPDATE provider_defaults d
                    SET default_embedding_provider_id = e.id
                    FROM selected e
                    WHERE d.owner_user_id = e.owner_user_id
                )
                UPDATE provider_registry_imports i
                SET embedding_imported=TRUE, imported_at=clock_timestamp()
                FROM selected e
                WHERE i.owner_user_id=e.owner_user_id;
                """;
            await using var embeddingCommand = new NpgsqlCommand(embeddingSql, connection, transaction);
            embeddingCommand.Parameters.AddWithValue("base_url", embedding.BaseUrl.AbsoluteUri);
            embeddingCommand.Parameters.AddWithValue("model", embedding.Model);
            embeddingCommand.Parameters.AddWithValue("timeout", (int)embedding.RequestTimeout.TotalSeconds);
            embeddingCommand.Parameters.AddWithValue("dimensions", embedding.Dimensions);
            await embeddingCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        const string backfillSql = """
            DROP TRIGGER IF EXISTS conversation_compactions_success_immutable
                ON conversation_compactions;

            UPDATE conversations c
            SET provider_id = d.default_chat_provider_id
            FROM provider_defaults d
            WHERE c.owner_user_id = d.owner_user_id
              AND c.provider_id IS NULL;

            UPDATE conversations c
            SET selected_model = p.model
            FROM providers p
            WHERE p.id = c.provider_id
              AND p.owner_user_id = c.owner_user_id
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
                ON p.id = c.provider_id AND p.owner_user_id = c.owner_user_id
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
                ON p.id = COALESCE(d.default_compaction_provider_id, d.default_chat_provider_id)
               AND p.owner_user_id = d.owner_user_id
            WHERE cc.owner_user_id = d.owner_user_id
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

            -- A providerless owner is a valid pre-authentication state for an
            -- interactive plugin. Harden legacy nullable columns only when every
            -- owner has a chat default and every existing row was backfilled.
            DO $migration$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM users u
                    LEFT JOIN provider_defaults d ON d.owner_user_id = u.id
                    WHERE d.default_chat_provider_id IS NULL
                ) AND NOT EXISTS (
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
