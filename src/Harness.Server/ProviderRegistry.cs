using Npgsql;

internal static class ProviderTypes
{
    internal const string LlamaCpp = "llama.cpp";
    internal const string Vllm = "vllm";
    internal const string Codex = "codex";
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
    int? EmbeddingDimensions = null)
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
        out ProviderConfigInput? input,
        out string? error)
    {
        if (!ProviderPluginDescriptors.TryGet(type, out var descriptor))
        {
            input = null; error = "Type must be 'llama.cpp', 'vllm', or 'codex'."; return false;
        }
        return TryNormalize(
            name, type, baseUrlValue, model, requestTimeoutSeconds, enabled,
            displayOrder, embeddingDimensions, descriptor, out input, out error);
    }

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
        if (!string.Equals(type, descriptor.Type, StringComparison.Ordinal))
        {
            input = null; error = "Provider type does not match the selected plugin."; return false;
        }
        var cleanName = name?.Trim();
        if (string.IsNullOrEmpty(cleanName) || cleanName.Length > 100)
        {
            input = null; error = "Name must contain 1 to 100 characters after trimming."; return false;
        }
        Uri? baseUrl = null;
        if (descriptor.RequiresBaseUrl && !TryNormalizeBaseUrl(baseUrlValue, out baseUrl))
        {
            input = null; error = "Base URL must be an absolute HTTP(S) URL of at most 2000 characters without query, fragment, or user information."; return false;
        }
        if (!descriptor.RequiresBaseUrl && !string.IsNullOrWhiteSpace(baseUrlValue))
        {
            input = null; error = "Base URL must be empty for this provider plugin."; return false;
        }
        var cleanModel = model?.Trim();
        if (string.IsNullOrEmpty(cleanModel) || cleanModel.Length > MaxModelLength)
        {
            input = null; error = "Model must contain 1 to 500 characters after trimming."; return false;
        }
        if (requestTimeoutSeconds is < 1 or > 600)
        {
            input = null; error = "Request timeout seconds must be from 1 to 600."; return false;
        }
        if (displayOrder < 0)
        {
            input = null; error = "Display order must be non-negative."; return false;
        }
        if (embeddingDimensions is < 1 or > EmbeddingSettings.MaxDimensions)
        {
            input = null; error = $"Embedding dimensions must be empty or an integer from 1 to {EmbeddingSettings.MaxDimensions}."; return false;
        }
        if (!descriptor.SupportsEmbeddingDimensions && embeddingDimensions is not null)
        {
            input = null; error = "Embedding dimensions are not supported by this provider plugin."; return false;
        }
        input = new(cleanName, type!, baseUrl?.AbsoluteUri, cleanModel, requestTimeoutSeconds, enabled, displayOrder, embeddingDimensions);
        error = null;
        return true;
    }

    internal static bool TryNormalize(
        string? name,
        string? type,
        string? baseUrlValue,
        string? model,
        int requestTimeoutSeconds,
        bool enabled,
        int displayOrder,
        out ProviderConfigInput? input,
        out string? error) =>
        TryNormalize(name, type, baseUrlValue, model, requestTimeoutSeconds, enabled, displayOrder, null, out input, out error);

    internal static bool TryNormalizeBaseUrl(string? value, out Uri? normalized)
    {
        normalized = null;
        var cleanValue = value?.Trim();
        if (string.IsNullOrEmpty(cleanValue)
            || cleanValue.Length > MaxBaseUrlLength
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

    internal static ProviderConfig Read(NpgsqlDataReader reader, int offset = 0) => new(
        reader.GetGuid(offset), reader.GetGuid(offset + 1), reader.GetString(offset + 2),
        reader.GetString(offset + 3), reader.IsDBNull(offset + 4) ? null : new Uri(reader.GetString(offset + 4)), reader.GetString(offset + 5),
        TimeSpan.FromSeconds(reader.GetInt32(offset + 6)), reader.GetBoolean(offset + 7), reader.GetInt32(offset + 8),
        reader.IsDBNull(offset + 9) ? null : reader.GetInt32(offset + 9));
}

internal sealed record ProviderConfigInput(
    string Name, string Type, string? BaseUrl, string Model,
    int RequestTimeoutSeconds, bool Enabled, int DisplayOrder, int? EmbeddingDimensions);

internal sealed record ProviderDefaults(Guid DefaultChatProviderId, Guid? DefaultCompactionProviderId, Guid? DefaultEmbeddingProviderId = null);

internal interface IProviderRegistryReader
{
    Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken);
    Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken);
    Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken);
    Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        GetDefaultCompactionAsync(ownerUserId, cancellationToken);
    Task<ProviderConfig?> GetDefaultEmbeddingAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        Task.FromResult<ProviderConfig?>(null);
}

internal sealed class ProviderRegistryStore(IConfiguration configuration) : IProviderRegistryReader
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions
            FROM providers WHERE id = @id AND owner_user_id = @owner_user_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    internal async Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions
            FROM provider_defaults d
            INNER JOIN providers p ON p.id = d.default_chat_provider_id AND p.owner_user_id = d.owner_user_id
            WHERE d.owner_user_id = @owner_user_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    internal async Task<ProviderConfig?> GetDefaultCompactionAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions
            FROM provider_defaults d
            INNER JOIN providers p
                ON p.id = COALESCE(d.default_compaction_provider_id, d.default_chat_provider_id)
               AND p.owner_user_id = d.owner_user_id
            WHERE d.owner_user_id = @owner_user_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    internal async Task<ProviderConfig?> GetDefaultEmbeddingAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions
            FROM provider_defaults d
            INNER JOIN providers p
                ON p.id = d.default_embedding_provider_id
               AND p.owner_user_id = d.owner_user_id
            WHERE d.owner_user_id = @owner_user_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ProviderConfig.Read(reader) : null;
    }

    internal async Task<ProviderConfig?> GetDefaultMemoryCuratorAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions
            FROM provider_defaults d
            INNER JOIN providers p
                ON p.id = COALESCE(d.default_memory_curator_provider_id,
                                   d.default_compaction_provider_id,
                                   d.default_chat_provider_id)
               AND p.owner_user_id = d.owner_user_id
            WHERE d.owner_user_id = @owner_user_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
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

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultMemoryCuratorAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultMemoryCuratorAsync(ownerUserId, cancellationToken);

    Task<ProviderConfig?> IProviderRegistryReader.GetDefaultEmbeddingAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken) => GetDefaultEmbeddingAsync(ownerUserId, cancellationToken);

    internal static async Task BootstrapAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!HasCompleteConfiguration(configuration, "LlamaCpp"))
        {
            return;
        }

        var chat = LlamaCppSettings.FromConfiguration(configuration);
        var compaction = HasCompleteConfiguration(configuration, "Compaction")
            ? CompactionSettings.FromConfiguration(configuration)
            : new CompactionSettings(chat.BaseUrl, chat.Model, chat.RequestTimeout);
        var chatUrl = chat.BaseUrl.AbsoluteUri;
        var compactionUrl = compaction.BaseUrl.AbsoluteUri;
        var distinctCompaction = chatUrl != compactionUrl
            || chat.Model != compaction.Model
            || chat.RequestTimeout != compaction.RequestTimeout;

        const string importSql = """
            WITH owners AS (
                SELECT u.id
                FROM users u
                WHERE NOT EXISTS (SELECT 1 FROM provider_registry_imports i WHERE i.owner_user_id = u.id)
            ), chat_insert AS (
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions)
                SELECT gen_random_uuid(), id, 'Default llama.cpp', 'llama.cpp', @chat_url, @chat_model, @chat_timeout, TRUE, 0, NULL
                FROM owners
                RETURNING id, owner_user_id
            ), compaction_insert AS (
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions)
                SELECT gen_random_uuid(), owner_user_id, 'Compaction llama.cpp', 'llama.cpp', @compaction_url, @compaction_model, @compaction_timeout, TRUE, 1, NULL
                FROM chat_insert
                WHERE @distinct_compaction
                RETURNING id, owner_user_id
            ), defaults_insert AS (
                INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id, default_compaction_provider_id)
                SELECT chat_insert.owner_user_id, chat_insert.id,
                       CASE WHEN @distinct_compaction THEN compaction_insert.id ELSE chat_insert.id END
                FROM chat_insert
                LEFT JOIN compaction_insert ON compaction_insert.owner_user_id = chat_insert.owner_user_id
                RETURNING owner_user_id, default_chat_provider_id
            )
            INSERT INTO provider_registry_imports (owner_user_id)
            SELECT owner_user_id FROM defaults_insert;
            """;
        await using (var command = new NpgsqlCommand(importSql, connection, transaction))
        {
            command.Parameters.AddWithValue("chat_url", chatUrl);
            command.Parameters.AddWithValue("chat_model", chat.Model);
            command.Parameters.AddWithValue("chat_timeout", (int)chat.RequestTimeout.TotalSeconds);
            command.Parameters.AddWithValue("compaction_url", compactionUrl);
            command.Parameters.AddWithValue("compaction_model", compaction.Model);
            command.Parameters.AddWithValue("compaction_timeout", (int)compaction.RequestTimeout.TotalSeconds);
            command.Parameters.AddWithValue("distinct_compaction", distinctCompaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (HasCompleteEmbeddingConfiguration(configuration))
        {
            var embedding = EmbeddingSettings.FromConfiguration(configuration);
            const string embeddingSql = """
                WITH owners AS (
                    SELECT u.id
                    FROM users u
                    INNER JOIN provider_registry_imports i ON i.owner_user_id = u.id
                    LEFT JOIN provider_defaults d ON d.owner_user_id = u.id
                    WHERE d.default_embedding_provider_id IS NULL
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
                          AND p.base_url = @base_url
                          AND p.model = @model
                          AND p.request_timeout_seconds = @timeout
                          AND (p.embedding_dimensions IS NULL OR p.embedding_dimensions = @dimensions)
                        ORDER BY CASE WHEN p.id = d.default_chat_provider_id THEN 0 ELSE 1 END, p.id
                        LIMIT 1
                    ) candidate ON TRUE
                ), reusable_update AS (
                    UPDATE providers p
                    SET embedding_dimensions = @dimensions
                    FROM reusable r
                    WHERE p.id = r.id
                      AND p.owner_user_id = r.owner_user_id
                      AND p.embedding_dimensions IS NULL
                    RETURNING p.id
                ), embedding_insert AS (
                    INSERT INTO providers (
                        id, owner_user_id, name, type, base_url, model,
                        request_timeout_seconds, enabled, display_order, embedding_dimensions)
                    SELECT gen_random_uuid(), o.id, 'Default embeddings', 'llama.cpp', @base_url, @model,
                           @timeout, TRUE,
                           (SELECT count(*)::integer FROM providers p WHERE p.owner_user_id = o.id),
                           @dimensions
                    FROM owners o
                    WHERE NOT EXISTS (SELECT 1 FROM reusable r WHERE r.owner_user_id = o.id)
                    RETURNING id, owner_user_id
                ), selected AS (
                    SELECT id, owner_user_id FROM reusable
                    UNION ALL
                    SELECT id, owner_user_id FROM embedding_insert
                )
                UPDATE provider_defaults d
                SET default_embedding_provider_id = e.id
                FROM selected e
                WHERE d.owner_user_id = e.owner_user_id;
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
            ALTER TABLE conversations ALTER COLUMN provider_id SET NOT NULL;
            ALTER TABLE conversations ALTER COLUMN selected_model SET NOT NULL;
            ALTER TABLE runs ALTER COLUMN provider_id SET NOT NULL;
            ALTER TABLE runs ALTER COLUMN provider_name SET NOT NULL;
            ALTER TABLE runs ALTER COLUMN provider_type SET NOT NULL;
            ALTER TABLE runs ALTER COLUMN provider_base_url DROP NOT NULL;
            ALTER TABLE runs ALTER COLUMN provider_model SET NOT NULL;
            ALTER TABLE runs ALTER COLUMN provider_request_timeout_seconds SET NOT NULL;
            ALTER TABLE conversation_compactions ALTER COLUMN provider_id SET NOT NULL;
            ALTER TABLE conversation_compactions ALTER COLUMN provider_name SET NOT NULL;
            ALTER TABLE conversation_compactions ALTER COLUMN provider_type SET NOT NULL;
            ALTER TABLE conversation_compactions ALTER COLUMN provider_base_url DROP NOT NULL;
            ALTER TABLE conversation_compactions ALTER COLUMN provider_model SET NOT NULL;
            ALTER TABLE conversation_compactions ALTER COLUMN provider_request_timeout_seconds SET NOT NULL;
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
