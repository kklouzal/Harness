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
