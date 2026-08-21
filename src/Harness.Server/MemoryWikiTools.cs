using System.Text;
using System.Text.Json;
using Npgsql;

internal static class MemoryWikiTools
{
    internal const string SearchName = "wiki_search";
    internal const string GetName = "wiki_get";
    internal const string UpsertName = "wiki_upsert";
    internal const int DefaultLimit = 10;
    internal const int MaxLimit = 20;
    internal const int MaxQueryLength = 200;
    internal const int MaxPathLength = 500;
    internal const int MaxTitleLength = 200;
    internal const int MaxMarkdownBytes = 1_048_576;
    internal const int MaxSnippetLength = 500;

    internal static readonly object SearchDefinition = new
    {
        type = "function",
        function = new
        {
            name = SearchName,
            description = "Search this agent's curated Memory Wiki. Embedded conversation memory is searched separately with memory_search.",
            strict = true,
            parameters = new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", minLength = 1, maxLength = MaxQueryLength },
                    limit = new { type = "integer", minimum = 1, maximum = MaxLimit }
                },
                required = new[] { "query" },
                additionalProperties = false
            }
        }
    };

    internal static readonly object GetDefinition = new
    {
        type = "function",
        function = new
        {
            name = GetName,
            description = "Read one page from this agent's curated Memory Wiki by its stable normalized path.",
            strict = true,
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", minLength = 1, maxLength = MaxPathLength }
                },
                required = new[] { "path" },
                additionalProperties = false
            }
        }
    };

    internal static readonly object UpsertDefinition = new
    {
        type = "function",
        function = new
        {
            name = UpsertName,
            description = "Create or replace one page in this agent's curated Memory Wiki. The normalized path is the stable key.",
            strict = true,
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", minLength = 1, maxLength = MaxPathLength },
                    title = new { type = "string", minLength = 1, maxLength = MaxTitleLength },
                    markdown = new { type = "string", minLength = 1, description = "Nonblank Markdown, at most 1 MiB UTF-8." }
                },
                required = new[] { "path", "title", "markdown" },
                additionalProperties = false
            }
        }
    };

    internal static bool IsKnown(string name) => name is SearchName or GetName or UpsertName;

    internal static bool TryParseSearchArguments(
        string json,
        out WikiSearchArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, SearchName, out var document, out error)) return false;
        using (document)
        {
            if (!HasExactProperties(document.RootElement, SearchName, ["query"], ["limit"], out error))
                return false;
            if (!document.RootElement.TryGetProperty("query", out var queryValue)
                || queryValue.ValueKind != JsonValueKind.String)
            {
                error = $"{SearchName} requires a string 'query'.";
                return false;
            }
            var query = queryValue.GetString()?.Trim();
            if (string.IsNullOrEmpty(query) || query.Length > MaxQueryLength)
            {
                error = $"{SearchName} query must contain 1 to {MaxQueryLength} characters after trimming.";
                return false;
            }

            var limit = DefaultLimit;
            if (document.RootElement.TryGetProperty("limit", out var limitValue)
                && (limitValue.ValueKind != JsonValueKind.Number
                    || !limitValue.TryGetInt32(out limit)
                    || limit is < 1 or > MaxLimit))
            {
                error = $"{SearchName} limit must be an integer from 1 to {MaxLimit}.";
                return false;
            }
            arguments = new WikiSearchArguments(query, limit);
            return true;
        }
    }

    internal static bool TryParseGetArguments(
        string json,
        out WikiGetArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, GetName, out var document, out error)) return false;
        using (document)
        {
            if (!HasExactProperties(document.RootElement, GetName, ["path"], [], out error)) return false;
            if (!document.RootElement.TryGetProperty("path", out var pathValue)
                || pathValue.ValueKind != JsonValueKind.String
                || !TryNormalizePath(pathValue.GetString(), out var path, out error))
            {
                error ??= $"{GetName} requires a valid string 'path'.";
                return false;
            }
            arguments = new WikiGetArguments(path!);
            return true;
        }
    }

    internal static bool TryParseUpsertArguments(
        string json,
        out WikiUpsertArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, UpsertName, out var document, out error)) return false;
        using (document)
        {
            if (!HasExactProperties(document.RootElement, UpsertName, ["path", "title", "markdown"], [], out error))
                return false;
            if (!document.RootElement.TryGetProperty("path", out var pathValue)
                || pathValue.ValueKind != JsonValueKind.String
                || !TryNormalizePath(pathValue.GetString(), out var path, out error))
            {
                error ??= $"{UpsertName} requires a valid string 'path'.";
                return false;
            }
            if (!document.RootElement.TryGetProperty("title", out var titleValue)
                || titleValue.ValueKind != JsonValueKind.String)
            {
                error = $"{UpsertName} requires a string 'title'.";
                return false;
            }
            var title = titleValue.GetString()?.Trim();
            if (string.IsNullOrEmpty(title) || title.Length > MaxTitleLength)
            {
                error = $"{UpsertName} title must contain 1 to {MaxTitleLength} characters after trimming.";
                return false;
            }
            if (!document.RootElement.TryGetProperty("markdown", out var markdownValue)
                || markdownValue.ValueKind != JsonValueKind.String)
            {
                error = $"{UpsertName} requires a string 'markdown'.";
                return false;
            }
            var markdown = markdownValue.GetString()!;
            if (string.IsNullOrWhiteSpace(markdown)
                || Encoding.UTF8.GetByteCount(markdown) > MaxMarkdownBytes)
            {
                error = $"{UpsertName} markdown must be nonblank and at most {MaxMarkdownBytes} UTF-8 bytes.";
                return false;
            }
            arguments = new WikiUpsertArguments(path!, title, markdown);
            return true;
        }
    }

    internal static bool TryNormalizePath(string? input, out string? path, out string? error)
    {
        path = input?.Trim().ToLowerInvariant();
        error = null;
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength)
        {
            error = $"Wiki path must contain 1 to {MaxPathLength} characters after trimming.";
            return false;
        }
        if (!char.IsAsciiLetterOrDigit(path[0]) || path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal))
        {
            error = "Wiki path must start with a letter or digit and must not contain empty segments or end with '/'.";
            return false;
        }
        foreach (var character in path)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '/' or '-'))
            {
                error = "Wiki path may contain only lowercase letters, digits, '.', '_', '-', and '/'.";
                return false;
            }
        }
        if (path.Split('/').Any(segment => segment is "." or ".."))
        {
            error = "Wiki path must not contain '.' or '..' segments.";
            return false;
        }
        return true;
    }

    private static bool TryParseObject(
        string json,
        string toolName,
        out JsonDocument document,
        out string? error)
    {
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
            error = $"{toolName} arguments must be valid JSON.";
            return false;
        }
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            document = null!;
            error = $"{toolName} arguments must be a JSON object.";
            return false;
        }
        error = null;
        return true;
    }

    private static bool HasExactProperties(
        JsonElement root,
        string toolName,
        string[] required,
        string[] optional,
        out string? error)
    {
        var allowed = required.Concat(optional).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                error = $"{toolName} arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                return false;
            }
            if (!seen.Add(property.Name))
            {
                error = $"{toolName} arguments contain duplicate property '{property.Name}'.";
                return false;
            }
        }
        var missing = required.FirstOrDefault(name => !seen.Contains(name));
        if (missing is not null)
        {
            error = $"{toolName} requires '{missing}'.";
            return false;
        }
        error = null;
        return true;
    }

    private static string Bound(string value, int length) => value.Length <= length ? value : value[..length];

    internal sealed record WikiSearchArguments(string Query, int Limit);
    internal sealed record WikiGetArguments(string Path);
    internal sealed record WikiUpsertArguments(string Path, string Title, string Markdown);
}

internal sealed class MemoryWikiStore
{
    private readonly string _connectionString;

    internal MemoryWikiStore(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    }

    internal MemoryWikiStore(string connectionString) => _connectionString = connectionString;

    internal async Task<IReadOnlyList<WikiSearchResult>> SearchAsync(
        Guid ownerUserId,
        Guid agentId,
        string query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id, path, title, markdown, created_at, updated_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id = @owner_user_id
              AND agent_id = @agent_id
              AND (title ILIKE ('%' || @query || '%')
                   OR path ILIKE ('%' || @query || '%')
                   OR markdown ILIKE ('%' || @query || '%'))
            ORDER BY updated_at DESC, path, id
            LIMIT @limit;
            """;
        var results = new List<WikiSearchResult>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var markdown = reader.GetString(3);
            results.Add(new WikiSearchResult(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                markdown.Length <= MemoryWikiTools.MaxSnippetLength
                    ? markdown
                    : markdown[..MemoryWikiTools.MaxSnippetLength],
                reader.GetDateTime(4), reader.GetDateTime(5)));
        }
        return results;
    }

    internal async Task<WikiPage?> GetAsync(
        Guid ownerUserId,
        Guid agentId,
        string path,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id, path, title, markdown, created_at, updated_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id AND path = @path;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("path", path);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadPage(reader)
            : null;
    }

    internal async Task<WikiPage?> GetByIdAsync(
        Guid ownerUserId,
        Guid agentId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id, path, title, markdown, created_at, updated_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id AND id = @id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPage(reader) : null;
    }

    internal async Task<IReadOnlyList<WikiPage>> ListRecentAsync(
        Guid ownerUserId,
        Guid agentId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id, path, title, markdown, created_at, updated_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
            ORDER BY updated_at DESC, path, id
            LIMIT @limit;
            """;
        var pages = new List<WikiPage>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) pages.Add(ReadPage(reader));
        return pages;
    }

    internal async Task<WikiPage> UpsertAsync(
        Guid ownerUserId,
        Guid agentId,
        string path,
        string title,
        string markdown,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO agent_memory_wiki_pages
                (id, owner_user_id, agent_id, path, title, markdown)
            SELECT gen_random_uuid(), @owner_user_id, @agent_id, @path, @title, @markdown
            FROM agents
            WHERE id = @agent_id AND owner_user_id = @owner_user_id
            ON CONFLICT (owner_user_id, agent_id, path) DO UPDATE
            SET title = EXCLUDED.title,
                markdown = EXCLUDED.markdown,
                updated_at = GREATEST(
                    clock_timestamp(), agent_memory_wiki_pages.updated_at + interval '1 microsecond')
            RETURNING id, path, title, markdown, created_at, updated_at;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("path", path);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("markdown", markdown);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Memory Wiki is unavailable for this agent.");
        return ReadPage(reader);
    }

    private static WikiPage ReadPage(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.GetDateTime(4), reader.GetDateTime(5));

    internal sealed record WikiSearchResult(
        Guid Id, string Path, string Title, string Snippet, DateTime CreatedAt, DateTime UpdatedAt);
    internal sealed record WikiPage(
        Guid Id, string Path, string Title, string Markdown, DateTime CreatedAt, DateTime UpdatedAt);
}

internal sealed class MemoryWriteQueue
{
    private readonly string _connectionString;

    internal MemoryWriteQueue(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    }

    internal MemoryWriteQueue(string connectionString) => _connectionString = connectionString;

    internal async Task<QueuedMemoryWrite> EnqueueAsync(
        Guid ownerUserId,
        Guid agentId,
        string content,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO memory_write_candidates (id, owner_user_id, agent_id, content)
            SELECT gen_random_uuid(), @owner_user_id, @agent_id, @content
            FROM agents
            WHERE id = @agent_id AND owner_user_id = @owner_user_id
            ON CONFLICT (
                owner_user_id,
                agent_id,
                (sha256(content::bytea)))
                WHERE status IN ('pending', 'processing')
            DO UPDATE SET id = memory_write_candidates.id
            RETURNING id, created_at, content;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("content", content);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Memory writes are unavailable for this agent.");
        if (!string.Equals(reader.GetString(2), content, StringComparison.Ordinal))
            throw new InvalidOperationException("Memory write content identity conflicted.");
        return new QueuedMemoryWrite(reader.GetGuid(0), reader.GetDateTime(1));
    }

    internal async Task<IReadOnlyList<MemoryWriteCandidate>> ClaimBatchAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            WITH eligible AS (
                SELECT owner_user_id, agent_id
                FROM memory_write_candidates
                WHERE (status = 'pending' AND available_at <= clock_timestamp())
                   OR (status = 'processing'
                       AND locked_at < clock_timestamp() - interval '30 minutes')
                ORDER BY created_at, id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            ), candidates AS (
                SELECT queued.id
                FROM memory_write_candidates queued
                JOIN eligible
                  ON eligible.owner_user_id = queued.owner_user_id
                 AND eligible.agent_id = queued.agent_id
                WHERE (queued.status = 'pending' AND queued.available_at <= clock_timestamp())
                   OR (queued.status = 'processing'
                       AND queued.locked_at < clock_timestamp() - interval '30 minutes')
                ORDER BY queued.created_at, queued.id
                FOR UPDATE OF queued SKIP LOCKED
                LIMIT @limit
            ), lease AS (
                SELECT gen_random_uuid() AS id
            )
            UPDATE memory_write_candidates queued
            SET status = 'processing',
                locked_at = clock_timestamp(),
                lease_id = lease.id,
                updated_at = clock_timestamp()
            FROM candidates, lease
            WHERE queued.id = candidates.id
            RETURNING queued.id, queued.owner_user_id, queued.agent_id,
                      queued.content, queued.attempts, queued.available_at,
                      queued.created_at, queued.lease_id;
            """;
        var results = new List<MemoryWriteCandidate>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new MemoryWriteCandidate(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetDateTime(5), reader.GetDateTime(6), reader.GetGuid(7)));
        }
        return results.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).ToArray();
    }

    internal async Task CompleteAsync(Guid id, Guid leaseId, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM memory_write_candidates WHERE id = @id AND status = 'processing' AND lease_id = @lease_id;", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("lease_id", leaseId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<bool> ApplyAndCompleteAsync(
        IReadOnlyList<MemoryWriteCandidate> candidates,
        IReadOnlyList<CuratorUpsert> operations,
        IReadOnlyList<ContextPage> suppliedContext,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0) return true;
        var first = candidates[0];
        var ids = candidates.Select(candidate => candidate.Id).ToArray();
        if (ids.Distinct().Count() != candidates.Count
            || candidates.Any(candidate => candidate.OwnerUserId != first.OwnerUserId
                || candidate.AgentId != first.AgentId || candidate.LeaseId != first.LeaseId))
            return false;
        var contextByPath = suppliedContext.ToDictionary(page => page.Path, StringComparer.Ordinal);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lease = new NpgsqlCommand("""
            SELECT id
            FROM memory_write_candidates
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id
            FOR UPDATE;
            """, connection, transaction))
        {
            lease.Parameters.AddWithValue("ids", ids);
            lease.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
            lease.Parameters.AddWithValue("agent_id", first.AgentId);
            lease.Parameters.AddWithValue("lease_id", first.LeaseId);
            var leasedCount = 0;
            await using (var reader = await lease.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) leasedCount++;
            if (leasedCount != candidates.Count)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        foreach (var operation in operations.OrderBy(operation => operation.Path, StringComparer.Ordinal))
        {
            // Row locks cannot protect a missing path. A transaction-scoped advisory lock makes
            // the existence check and insert/update atomic with other curator transactions.
            await using (var pathLock = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended(@scope_path, 0));",
                connection, transaction))
            {
                pathLock.Parameters.AddWithValue("scope_path",
                    $"{first.OwnerUserId:D}/{first.AgentId:D}/{operation.Path}");
                await pathLock.ExecuteNonQueryAsync(cancellationToken);
            }

            Guid? currentId = null;
            DateTime? currentUpdatedAt = null;
            await using (var current = new NpgsqlCommand("""
                SELECT id, updated_at
                FROM agent_memory_wiki_pages
                WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id AND path = @path
                FOR UPDATE;
                """, connection, transaction))
            {
                current.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
                current.Parameters.AddWithValue("agent_id", first.AgentId);
                current.Parameters.AddWithValue("path", operation.Path);
                await using var reader = await current.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    currentId = reader.GetGuid(0);
                    currentUpdatedAt = reader.GetDateTime(1);
                }
            }

            contextByPath.TryGetValue(operation.Path, out var observed);
            var operationClaimsExisting = operation.ExistingPageId.HasValue
                || operation.ExistingUpdatedAt.HasValue;
            var validExisting = currentId.HasValue
                && observed is not null
                && operation.ExistingPageId.HasValue
                && operation.ExistingUpdatedAt.HasValue
                && observed.Id == operation.ExistingPageId.Value
                && observed.UpdatedAt == operation.ExistingUpdatedAt.Value
                && currentId.Value == operation.ExistingPageId.Value
                && currentUpdatedAt!.Value == operation.ExistingUpdatedAt.Value;
            var validNew = !currentId.HasValue && observed is null && !operationClaimsExisting;
            if (!validExisting && !validNew)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            var writeSql = validExisting ? """
                UPDATE agent_memory_wiki_pages
                SET title = @title, markdown = @markdown,
                    updated_at = GREATEST(clock_timestamp(), updated_at + interval '1 microsecond')
                WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id AND path = @path
                  AND id = @existing_page_id AND updated_at = @existing_updated_at;
                """ : """
                INSERT INTO agent_memory_wiki_pages (
                    id, owner_user_id, agent_id, path, title, markdown)
                VALUES (gen_random_uuid(), @owner_user_id, @agent_id, @path, @title, @markdown)
                ON CONFLICT (owner_user_id, agent_id, path) DO NOTHING;
                """;
            await using var write = new NpgsqlCommand(writeSql, connection, transaction);
            write.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
            write.Parameters.AddWithValue("agent_id", first.AgentId);
            write.Parameters.AddWithValue("path", operation.Path);
            write.Parameters.AddWithValue("title", operation.Title);
            write.Parameters.AddWithValue("markdown", operation.Markdown);
            if (validExisting)
            {
                write.Parameters.AddWithValue("existing_page_id", operation.ExistingPageId!.Value);
                write.Parameters.AddWithValue("existing_updated_at", operation.ExistingUpdatedAt!.Value);
            }
            if (await write.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await using (var complete = new NpgsqlCommand("""
            DELETE FROM memory_write_candidates
            WHERE id = ANY(@ids) AND status = 'processing' AND lease_id = @lease_id;
            """, connection, transaction))
        {
            complete.Parameters.AddWithValue("ids", ids);
            complete.Parameters.AddWithValue("lease_id", first.LeaseId);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != candidates.Count)
                throw new InvalidOperationException("Memory curator lease changed before completion.");
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal Task<bool> RetryBatchAsync(
        IReadOnlyList<MemoryWriteCandidate> candidates,
        string error,
        CancellationToken cancellationToken = default) =>
        TransitionBatchAsync(candidates, error, """
            UPDATE memory_write_candidates
            SET status = 'pending', attempts = attempts + 1,
                available_at = clock_timestamp()
                    + make_interval(secs => LEAST(900, (attempts + 1) * 30)),
                locked_at = NULL, lease_id = NULL,
                last_error = @error, updated_at = clock_timestamp()
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    internal Task<bool> ReleaseBatchAsync(
        IReadOnlyList<MemoryWriteCandidate> candidates,
        CancellationToken cancellationToken = default) =>
        TransitionBatchAsync(candidates, null, """
            UPDATE memory_write_candidates
            SET status = 'pending', locked_at = NULL, lease_id = NULL,
                available_at = clock_timestamp(), updated_at = clock_timestamp()
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    internal Task<bool> FailBatchAsync(
        IReadOnlyList<MemoryWriteCandidate> candidates,
        string error,
        CancellationToken cancellationToken = default) =>
        TransitionBatchAsync(candidates, error, """
            UPDATE memory_write_candidates
            SET status = 'failed', attempts = attempts + 1,
                locked_at = NULL, lease_id = NULL,
                last_error = @error, updated_at = clock_timestamp()
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    private async Task<bool> TransitionBatchAsync(
        IReadOnlyList<MemoryWriteCandidate> candidates,
        string? error,
        string sql,
        CancellationToken cancellationToken)
    {
        if (candidates.Count == 0) return true;
        var first = candidates[0];
        var ids = candidates.Select(candidate => candidate.Id).ToArray();
        if (ids.Distinct().Count() != candidates.Count
            || candidates.Any(candidate => candidate.OwnerUserId != first.OwnerUserId
                || candidate.AgentId != first.AgentId || candidate.LeaseId != first.LeaseId))
            return false;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ids", ids);
        command.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", first.AgentId);
        command.Parameters.AddWithValue("lease_id", first.LeaseId);
        if (error is not null)
            command.Parameters.AddWithValue("error", error.Length <= 1_000 ? error : error[..1_000]);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != candidates.Count)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal sealed record QueuedMemoryWrite(Guid Id, DateTime CreatedAt);
    internal sealed record MemoryWriteCandidate(
        Guid Id, Guid OwnerUserId, Guid AgentId, string Content, int Attempts,
        DateTime AvailableAt, DateTime CreatedAt, Guid LeaseId);
    internal sealed record ContextPage(string Path, Guid Id, DateTime UpdatedAt);
    internal sealed record CuratorUpsert(
        string Path, string Title, string Markdown, Guid? ExistingPageId, DateTime? ExistingUpdatedAt);
}
