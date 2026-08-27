using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal static class MemoryTools
{
    internal const string SearchName = "memory_search";
    internal const string GetName = "memory_get";
    internal const string WriteName = "memory_write";
    internal const int DefaultLimit = 4;
    internal const int MaxLimit = 12;
    internal const int MaxQueryLength = 2_000;
    internal const int MaxContentLength = 32_768;
    internal const int MaxProviderResponseBytes = 1_048_576;

    internal static readonly HarnessToolDefinition SearchToolDefinition = new(
        SearchName,
        "Search this agent's durable memory. Curated Memory Wiki results are authoritative and are returned before embedded conversation memory.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                query = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxQueryLength,
                    description = "Natural-language memory query."
                },
                limit = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = MaxLimit,
                    description = "Maximum results to return."
                }
            },
            required = new[] { "query" },
            additionalProperties = false
        }));

    internal static readonly HarnessToolDefinition GetToolDefinition = new(
        GetName,
        "Read one durable Memory Wiki page or embedded conversation memory previously returned by memory_search. Access is restricted to this agent.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                id = new
                {
                    type = "string",
                    description = "Typed memory identifier returned by memory_search."
                }
            },
            required = new[] { "id" },
            additionalProperties = false
        }));

    internal static readonly HarnessToolDefinition WriteToolDefinition = new(
        WriteName,
        "Queue candidate information for asynchronous reconciliation into this agent's curated Memory Wiki. This does not edit the Wiki synchronously.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                content = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxContentLength,
                    description = "Nonblank candidate information for the memory curator."
                }
            },
            required = new[] { "content" },
            additionalProperties = false
        }));

    internal static bool IsKnown(string name) => name is SearchName or GetName or WriteName;

    internal static bool TryParseSearchArguments(
        string json,
        out MemorySearchArguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (document)
        {
            var root = document.RootElement;
            var seenQuery = false;
            var seenLimit = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name == "query")
                {
                    if (seenQuery)
                    {
                        error = "memory_search arguments contain duplicate property 'query'.";
                        return false;
                    }
                    seenQuery = true;
                }
                else if (property.Name == "limit")
                {
                    if (seenLimit)
                    {
                        error = "memory_search arguments contain duplicate property 'limit'.";
                        return false;
                    }
                    seenLimit = true;
                }
                else
                {
                    error = $"memory_search arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                    return false;
                }
            }

            if (!seenQuery
                || !root.TryGetProperty("query", out var queryValue)
                || queryValue.ValueKind != JsonValueKind.String)
            {
                error = "memory_search requires a string 'query'.";
                return false;
            }

            var query = queryValue.GetString()?.Trim();
            if (string.IsNullOrEmpty(query) || query.Length > MaxQueryLength)
            {
                error = $"memory_search query must contain 1 to {MaxQueryLength} characters after trimming.";
                return false;
            }

            var limit = DefaultLimit;
            if (root.TryGetProperty("limit", out var limitValue)
                && (limitValue.ValueKind != JsonValueKind.Number
                    || !limitValue.TryGetInt32(out limit)
                    || limit is < 1 or > MaxLimit))
            {
                error = $"memory_search limit must be an integer from 1 to {MaxLimit}.";
                return false;
            }

            arguments = new MemorySearchArguments(query, limit);
            return true;
        }
    }

    internal static bool TryParseGetArguments(
        string json,
        out MemoryGetArguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (document)
        {
            var root = document.RootElement;
            var seenId = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name != "id")
                {
                    error = $"memory_get arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                    return false;
                }
                if (seenId)
                {
                    error = "memory_get arguments contain duplicate property 'id'.";
                    return false;
                }
                seenId = true;
            }

            if (!seenId
                || !root.TryGetProperty("id", out var idValue)
                || idValue.ValueKind != JsonValueKind.String
                || !TryParseStableId(idValue.GetString(), out var source, out var id))
            {
                error = "memory_get requires 'id' in canonical 'wiki:<uuid>' or 'message:<uuid>' form.";
                return false;
            }

            arguments = new MemoryGetArguments(source!, id);
            return true;
        }
    }

    internal static bool TryParseWriteArguments(
        string json,
        out MemoryWriteArguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        if (!TryParseObject(json, out var document, out error)) return false;
        using (document)
        {
            var seenContent = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name != "content")
                {
                    error = $"memory_write arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                    return false;
                }
                if (seenContent)
                {
                    error = "memory_write arguments contain duplicate property 'content'.";
                    return false;
                }
                seenContent = true;
            }

            if (!seenContent
                || !document.RootElement.TryGetProperty("content", out var contentValue)
                || contentValue.ValueKind != JsonValueKind.String)
            {
                error = "memory_write requires a string 'content'.";
                return false;
            }
            var content = contentValue.GetString()?.Trim();
            if (string.IsNullOrEmpty(content) || content.EnumerateRunes().Count() > MaxContentLength)
            {
                error = $"memory_write content must contain 1 to {MaxContentLength} characters after trimming.";
                return false;
            }
            arguments = new MemoryWriteArguments(content);
            return true;
        }
    }

    private static bool TryParseObject(
        string json,
        out JsonDocument document,
        out string? error)
    {
        error = null;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
        }
        catch (JsonException)
        {
            document = null!;
            error = "Memory tool arguments must be valid JSON.";
            return false;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            document = null!;
            error = "Memory tool arguments must be a JSON object.";
            return false;
        }

        return true;
    }

    private static string Bound(string value, int length) =>
        value.Length <= length ? value : value[..length];

    internal static string StableId(string source, Guid id) => $"{source.ToLowerInvariant()}:{id:D}";

    private static bool TryParseStableId(string? value, out string? source, out Guid id)
    {
        source = null;
        id = default;
        if (value is null || value != value.Trim()) return false;
        var separator = value.IndexOf(':');
        if (separator <= 0 || value.IndexOf(':', separator + 1) >= 0) return false;
        var candidateSource = value[..separator].ToLowerInvariant();
        var candidateId = value[(separator + 1)..];
        if (candidateSource is not ("wiki" or "message")
            || candidateId != candidateId.Trim()
            || !Guid.TryParseExact(candidateId, "D", out id)) return false;
        source = candidateSource;
        return true;
    }

    internal sealed record MemorySearchArguments(string Query, int Limit);
    internal sealed record MemoryGetArguments(string Source, Guid Id);
    internal sealed record MemoryWriteArguments(string Content);
}

internal sealed class MemoryStore
{
    private const int IndexVersion = 1;
    private const int MaxIndexErrorLength = 1_000;
    private readonly string _connectionString;
    private readonly IProviderRegistryReader _providerRegistry;
    private readonly IHttpClientFactory httpClientFactory;
    private readonly ProviderAdapterCatalog? _providerAdapters;

    [ActivatorUtilitiesConstructor]
    public MemoryStore(
        IConfiguration configuration,
        IProviderRegistryReader providerRegistry,
        IHttpClientFactory httpClientFactory,
        ProviderAdapterCatalog? providerAdapters = null)
    {
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
        _providerRegistry = providerRegistry;
        this.httpClientFactory = httpClientFactory;
        _providerAdapters = providerAdapters;
    }

    internal MemoryStore(
        IConfiguration configuration,
        EmbeddingSettings _,
        IHttpClientFactory httpClientFactory)
        : this(configuration, new ProviderRegistryStore(configuration), httpClientFactory, null)
    {
    }
    private sealed record EmbeddingProviderSnapshot(
        ProviderConfig Provider,
        int Dimensions)
    {
        internal Guid ProviderId => Provider.Id;
        internal string Model => Provider.Model;
        internal string Identity => Provider.Id.ToString("D");
    }

    internal async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        Guid ownerUserId,
        Guid agentId,
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        var provider = await ResolveProviderAsync(ownerUserId, cancellationToken);
        var queryEmbedding = await EmbedAsync(provider, query, cancellationToken);
        var vector = ToVectorLiteral(queryEmbedding);
        var candidateLimit = Math.Max(40, limit * 8);
        const string sql = """
            WITH query_terms AS (
                SELECT DISTINCT term
                FROM regexp_split_to_table(lower(@query), '[^[:alnum:]]+') AS term
                WHERE char_length(term) >= 2
                ORDER BY term
                LIMIT 32
            ),
            candidates AS (
                SELECT am.memory_id, m.conversation_id, m.role, m.content, m.created_at,
                       1 - (am.embedding OPERATOR(public.<=>) @embedding::public.vector) AS semantic_score
                FROM agent_memories am
                JOIN messages m
                  ON m.id = am.source_message_id
                 AND m.owner_user_id = @owner_user_id
                 AND m.conversation_id = am.conversation_id
                 AND m.role IN ('user', 'assistant')
                 AND m.content = am.content
                JOIN conversations c
                  ON c.id = m.conversation_id
                 AND c.owner_user_id = @owner_user_id
                 AND c.agent_id = @agent_id
                WHERE am.owner_user_id = @owner_user_id
                  AND am.agent_id = @agent_id
                  AND am.embedding_provider = @embedding_provider
                  AND am.embedding_model = @embedding_model
                  AND am.embedding_dimensions = @embedding_dimensions
                  AND am.index_version = @index_version
                ORDER BY am.embedding OPERATOR(public.<=>) @embedding::public.vector,
                         m.created_at DESC, am.memory_id
                LIMIT @candidate_limit
            ),
            scored AS (
                SELECT c.*,
                       COALESCE((
                           SELECT count(*)::double precision
                                  / NULLIF((SELECT count(*) FROM query_terms), 0)
                           FROM query_terms qt
                           WHERE lower(c.content) LIKE ('%' || qt.term || '%')
                       ), 0) AS lexical_score,
                       exp(-GREATEST(0, EXTRACT(EPOCH FROM (clock_timestamp() - c.created_at)))
                           / (365.0 * 86400.0)) AS recency_score,
                       COALESCE(ARRAY(
                           SELECT qt.term
                           FROM query_terms qt
                           WHERE lower(c.content) LIKE ('%' || qt.term || '%')
                           ORDER BY qt.term
                           LIMIT 8
                       ), ARRAY[]::text[]) AS matched_terms
                FROM candidates c
            )
            SELECT memory_id, conversation_id, role, content, created_at,
                   semantic_score, lexical_score, recency_score,
                   semantic_score + (0.08 * lexical_score) + (0.02 * recency_score) AS score,
                   matched_terms
            FROM scored
            ORDER BY score DESC, semantic_score DESC, created_at DESC, memory_id
            LIMIT @candidate_limit;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("embedding_provider", provider.Identity);
        command.Parameters.AddWithValue("embedding_model", provider.Model);
        command.Parameters.AddWithValue("embedding_dimensions", provider.Dimensions);
        command.Parameters.AddWithValue("index_version", IndexVersion);
        command.Parameters.AddWithValue("embedding", vector);
        command.Parameters.AddWithValue("candidate_limit", candidateLimit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var candidates = new List<MemorySearchResult>();
        while (await reader.ReadAsync(cancellationToken))
        {
            candidates.Add(new MemorySearchResult(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetDateTime(4),
                reader.GetDouble(5),
                reader.GetDouble(6),
                reader.GetDouble(7),
                reader.GetDouble(8),
                reader.GetFieldValue<string[]>(9)));
        }

        // Keep exact duplicate content and one long conversation from monopolizing
        // a small result set. Ordering remains the deterministic SQL rank order.
        var results = new List<MemorySearchResult>(limit);
        var normalizedContents = new HashSet<string>(StringComparer.Ordinal);
        var conversationCounts = new Dictionary<Guid, int>();
        foreach (var candidate in candidates)
        {
            var normalized = NormalizeForDiversity(candidate.Content);
            if (!normalizedContents.Add(normalized)) continue;
            conversationCounts.TryGetValue(candidate.ConversationId, out var conversationCount);
            if (conversationCount >= 2) continue;
            conversationCounts[candidate.ConversationId] = conversationCount + 1;
            results.Add(candidate);
            if (results.Count == limit) break;
        }
        return results;
    }

    internal async Task<MemoryRecord?> GetAsync(
        Guid ownerUserId,
        Guid agentId,
        Guid memoryId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT am.memory_id, m.conversation_id, m.id, m.role, m.content, m.created_at
            FROM agent_memories am
            JOIN messages m
              ON m.id = am.source_message_id
             AND m.owner_user_id = @owner_user_id
             AND m.conversation_id = am.conversation_id
             AND m.role IN ('user', 'assistant')
            JOIN conversations c
              ON c.id = m.conversation_id
             AND c.owner_user_id = @owner_user_id
             AND c.agent_id = @agent_id
            WHERE am.memory_id = @memory_id
              AND am.owner_user_id = @owner_user_id
              AND am.agent_id = @agent_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("memory_id", memoryId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new MemoryRecord(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                reader.GetString(3), reader.GetString(4), reader.GetDateTime(5))
            : null;
    }

    internal async Task EnqueueBackfillAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO memory_index_jobs (source_message_id)
            SELECT m.id
            FROM messages m
            JOIN conversations c
              ON c.id = m.conversation_id
             AND c.owner_user_id = m.owner_user_id
            JOIN provider_defaults d
              ON d.owner_user_id = m.owner_user_id
            JOIN providers p
              ON p.id = d.default_embedding_provider_id
             AND p.owner_user_id = d.owner_user_id
             AND p.enabled
             AND p.embedding_dimensions IS NOT NULL
            LEFT JOIN agent_memories am ON am.source_message_id = m.id
            WHERE m.role IN ('user', 'assistant')
              AND (am.source_message_id IS NULL
                   OR am.owner_user_id <> m.owner_user_id
                   OR am.agent_id <> c.agent_id
                   OR am.conversation_id <> m.conversation_id
                   OR am.role <> m.role
                   OR am.content <> m.content
                   OR am.content_hash IS NULL
                   OR am.embedding_provider <> p.id::text
                   OR am.embedding_model <> p.model
                   OR am.embedding_dimensions <> p.embedding_dimensions
                   OR am.index_version <> @index_version)
            ON CONFLICT (source_message_id) DO NOTHING;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("index_version", IndexVersion);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<bool> ProcessNextIndexJobAsync(CancellationToken cancellationToken)
    {
        var sourceMessageId = await ClaimNextIndexJobAsync(cancellationToken);
        if (sourceMessageId is null) return false;

        try
        {
            var source = await LoadSourceAsync(sourceMessageId.Value, cancellationToken);
            if (source is null)
            {
                await CompleteIndexJobAsync(sourceMessageId.Value, cancellationToken);
                return true;
            }

            var provider = await ResolveProviderAsync(source.OwnerUserId, cancellationToken);

            var contentHash = SHA256.HashData(Encoding.UTF8.GetBytes(source.Content));
            if (source.Memory is not null
                && source.Memory.ContentHash is not null
                && CryptographicOperations.FixedTimeEquals(source.Memory.ContentHash, contentHash)
                && source.Memory.Provider == provider.Identity
                && source.Memory.Model == provider.Model
                && source.Memory.Dimensions == provider.Dimensions
                && source.Memory.IndexVersion == IndexVersion
                && source.Memory.Content == source.Content)
            {
                await CompleteIndexJobAsync(sourceMessageId.Value, cancellationToken);
                return true;
            }

            var embedding = await EmbedAsync(provider, source.Content, cancellationToken);
            await UpsertMemoryAsync(source, provider, contentHash, embedding, cancellationToken);
            await CompleteIndexJobAsync(sourceMessageId.Value, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ReleaseIndexJobAsync(sourceMessageId.Value, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            await RetryIndexJobAsync(sourceMessageId.Value, exception.Message, cancellationToken);
            return true;
        }
    }

    private async Task<Guid?> ClaimNextIndexJobAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            WITH candidate AS (
                SELECT source_message_id
                FROM memory_index_jobs
                WHERE available_at <= clock_timestamp()
                  AND (locked_at IS NULL OR locked_at < clock_timestamp() - interval '10 minutes')
                ORDER BY available_at, created_at, source_message_id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE memory_index_jobs j
            SET locked_at = clock_timestamp(), updated_at = clock_timestamp()
            FROM candidate
            WHERE j.source_message_id = candidate.source_message_id
            RETURNING j.source_message_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    private async Task<IndexSource?> LoadSourceAsync(Guid sourceMessageId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT m.id, m.owner_user_id, c.agent_id, m.conversation_id, m.role, m.content, m.created_at,
                   am.content_hash, am.embedding_provider, am.embedding_model,
                   am.embedding_dimensions, am.index_version, am.content
            FROM messages m
            JOIN conversations c
              ON c.id = m.conversation_id
             AND c.owner_user_id = m.owner_user_id
            LEFT JOIN agent_memories am ON am.source_message_id = m.id
            WHERE m.id = @source_message_id
              AND m.role IN ('user', 'assistant');
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("source_message_id", sourceMessageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        ExistingMemory? memory = null;
        if (!reader.IsDBNull(8))
        {
            memory = new ExistingMemory(
                reader.IsDBNull(7) ? null : reader.GetFieldValue<byte[]>(7),
                reader.GetString(8), reader.GetString(9), reader.GetInt32(10),
                reader.GetInt32(11), reader.GetString(12));
        }
        return new IndexSource(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
            reader.GetString(4), reader.GetString(5), reader.GetDateTime(6), memory);
    }

    private async Task UpsertMemoryAsync(
        IndexSource source,
        EmbeddingProviderSnapshot provider,
        byte[] contentHash,
        float[] embedding,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO agent_memories (
                memory_id, owner_user_id, agent_id, conversation_id, source_message_id,
                role, content, content_hash, embedding, embedding_provider, embedding_model,
                embedding_dimensions, index_version, created_at, embedded_at, updated_at)
            VALUES (
                @memory_id, @owner_user_id, @agent_id, @conversation_id, @source_message_id,
                @role, @content, @content_hash, @embedding::public.vector, @embedding_provider,
                @embedding_model, @embedding_dimensions, @index_version, @created_at,
                clock_timestamp(), clock_timestamp())
            ON CONFLICT (source_message_id) DO UPDATE
            SET owner_user_id = EXCLUDED.owner_user_id,
                agent_id = EXCLUDED.agent_id,
                conversation_id = EXCLUDED.conversation_id,
                role = EXCLUDED.role,
                content = EXCLUDED.content,
                content_hash = EXCLUDED.content_hash,
                embedding = EXCLUDED.embedding,
                embedding_provider = EXCLUDED.embedding_provider,
                embedding_model = EXCLUDED.embedding_model,
                embedding_dimensions = EXCLUDED.embedding_dimensions,
                index_version = EXCLUDED.index_version,
                created_at = EXCLUDED.created_at,
                embedded_at = clock_timestamp(),
                updated_at = clock_timestamp();
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("memory_id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner_user_id", source.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", source.AgentId);
        command.Parameters.AddWithValue("conversation_id", source.ConversationId);
        command.Parameters.AddWithValue("source_message_id", source.Id);
        command.Parameters.AddWithValue("role", source.Role);
        command.Parameters.AddWithValue("content", source.Content);
        command.Parameters.AddWithValue("content_hash", NpgsqlDbType.Bytea, contentHash);
        command.Parameters.AddWithValue("embedding", ToVectorLiteral(embedding));
        command.Parameters.AddWithValue("embedding_provider", provider.Identity);
        command.Parameters.AddWithValue("embedding_model", provider.Model);
        command.Parameters.AddWithValue("embedding_dimensions", provider.Dimensions);
        command.Parameters.AddWithValue("index_version", IndexVersion);
        command.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, source.CreatedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task CompleteIndexJobAsync(Guid sourceMessageId, CancellationToken cancellationToken)
    {
        await ExecuteJobCommandAsync(
            "DELETE FROM memory_index_jobs WHERE source_message_id = @source_message_id",
            sourceMessageId,
            cancellationToken);
    }

    private async Task ReleaseIndexJobAsync(Guid sourceMessageId, CancellationToken cancellationToken)
    {
        await ExecuteJobCommandAsync(
            "UPDATE memory_index_jobs SET locked_at = NULL, updated_at = clock_timestamp() WHERE source_message_id = @source_message_id",
            sourceMessageId,
            cancellationToken);
    }

    private async Task RetryIndexJobAsync(
        Guid sourceMessageId,
        string error,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE memory_index_jobs
            SET attempts = attempts + 1,
                available_at = clock_timestamp()
                    + make_interval(secs => LEAST(300, power(2, LEAST(attempts, 8))::integer)),
                locked_at = NULL,
                last_error = @error,
                updated_at = clock_timestamp()
            WHERE source_message_id = @source_message_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("source_message_id", sourceMessageId);
        command.Parameters.AddWithValue("error", Bound(error, MaxIndexErrorLength));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ExecuteJobCommandAsync(
        string sql,
        Guid sourceMessageId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("source_message_id", sourceMessageId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<EmbeddingProviderSnapshot> ResolveProviderAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        var provider = await _providerRegistry.GetDefaultEmbeddingAsync(ownerUserId, cancellationToken);
        if (provider is null || !provider.Enabled || provider.EmbeddingDimensions is null)
            throw new InvalidOperationException("No enabled default embedding provider is configured for this owner.");
        if (_providerAdapters is not null
            && !_providerAdapters.TryResolveCapability<IProviderEmbeddingCapability>(
                provider.Type, out _))
            throw new InvalidOperationException(
                "The default embedding provider does not expose embedding capability.");
        return new EmbeddingProviderSnapshot(provider, provider.EmbeddingDimensions.Value);
    }

    private async Task<float[]> EmbedAsync(
        EmbeddingProviderSnapshot provider,
        string input,
        CancellationToken cancellationToken)
    {
        if (_providerAdapters is not null)
        {
            return await _providerAdapters
                .ResolveCapability<IProviderEmbeddingCapability>(provider.Provider.Type)
                .EmbedAsync(provider.Provider, input, provider.Dimensions, cancellationToken);
        }

        // Compatibility path for isolated tests and older embedders constructed without a plugin catalog.
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = provider.Model,
            input
        });
        if (requestBytes.Length > HarnessProviderLimits.MaxProviderRequestBytes)
            throw new InvalidOperationException("Embedding request exceeded the 4 MiB limit.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.Provider.RequestTimeout);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(provider.Provider.RequireBaseUrl(), "v1/embeddings"))
        {
            Content = new ByteArrayContent(requestBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var client = httpClientFactory.CreateClient("embeddings.llama.cpp");
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Embedding provider returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }
        if (response.Content.Headers.ContentLength > MemoryTools.MaxProviderResponseBytes)
            throw new InvalidOperationException("Embedding provider response exceeded the 1 MiB limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var document = await ReadBoundedJsonAsync(stream, timeout.Token);
        return ParseEmbeddingResponse(document.RootElement, provider.Dimensions);
    }

    internal static float[] ParseEmbeddingResponse(JsonElement root, int expectedDimensions)
    {
        if (!root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() != 1
            || data[0].ValueKind != JsonValueKind.Object
            || !data[0].TryGetProperty("index", out var index)
            || !index.TryGetInt32(out var indexValue)
            || indexValue != 0
            || !data[0].TryGetProperty("embedding", out var embeddingValue)
            || embeddingValue.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Embedding provider returned an invalid embedding response.");
        }

        var actualDimensions = embeddingValue.GetArrayLength();
        if (actualDimensions != expectedDimensions)
        {
            throw new InvalidOperationException(
                $"Embedding provider returned an embedding with {actualDimensions} dimensions; expected {expectedDimensions}.");
        }

        var embedding = new float[expectedDimensions];
        var offset = 0;
        foreach (var value in embeddingValue.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Number
                || !value.TryGetSingle(out var component)
                || !float.IsFinite(component))
            {
                throw new InvalidOperationException("Embedding provider returned an invalid embedding component.");
            }
            embedding[offset++] = component;
        }
        return embedding;
    }

    private static async Task<JsonDocument> ReadBoundedJsonAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[8_192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > MemoryTools.MaxProviderResponseBytes)
                throw new InvalidOperationException("Embedding provider response exceeded the 1 MiB limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        try
        {
            return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Embedding provider returned invalid JSON.", exception);
        }
    }

    internal static string ToVectorLiteral(IReadOnlyList<float> values)
    {
        var builder = new StringBuilder(values.Count * 12 + 2);
        builder.Append('[');
        for (var index = 0; index < values.Count; index++)
        {
            if (index != 0) builder.Append(',');
            builder.Append(values[index].ToString("R", CultureInfo.InvariantCulture));
        }
        builder.Append(']');
        return builder.ToString();
    }

    private static string NormalizeForDiversity(string content) =>
        string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();

    private static string Bound(string value, int length) =>
        value.Length <= length ? value : value[..length];

    internal sealed record MemorySearchResult(
        Guid Id,
        Guid ConversationId,
        string Role,
        string Content,
        DateTime CreatedAt,
        double SemanticScore,
        double LexicalScore,
        double RecencyScore,
        double Score,
        IReadOnlyList<string> MatchedTerms);

    internal sealed record MemoryRecord(
        Guid Id,
        Guid ConversationId,
        Guid SourceMessageId,
        string Role,
        string Content,
        DateTime CreatedAt);

    private sealed record ExistingMemory(
        byte[]? ContentHash,
        string Provider,
        string Model,
        int Dimensions,
        int IndexVersion,
        string Content);

    private sealed record IndexSource(
        Guid Id,
        Guid OwnerUserId,
        Guid AgentId,
        Guid ConversationId,
        string Role,
        string Content,
        DateTime CreatedAt,
        ExistingMemory? Memory);
}

internal sealed class MemoryIndexWorker(
    MemoryStore memoryStore,
    DatabaseInitializationReadiness readiness,
    ILogger<MemoryIndexWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ErrorDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await memoryStore.EnqueueBackfillAsync(stoppingToken);
                var processed = false;
                for (var index = 0; index < 20; index++)
                {
                    if (!await memoryStore.ProcessNextIndexJobAsync(stoppingToken)) break;
                    processed = true;
                }
                if (!processed) await Task.Delay(IdleDelay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Memory indexing pass failed; it will be retried");
                await Task.Delay(ErrorDelay, stoppingToken);
            }
        }
    }
}
