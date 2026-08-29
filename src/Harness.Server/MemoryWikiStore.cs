using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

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
            WITH query_terms AS (
                SELECT DISTINCT term
                FROM regexp_split_to_table(lower(@query), '[^[:alnum:]]+') AS term
                WHERE char_length(term) >= 2
                ORDER BY term
                LIMIT 32
            ), scored AS (
                SELECT page.*,
                       COALESCE((
                           SELECT count(*)::double precision
                                  / NULLIF((SELECT count(*) FROM query_terms), 0)
                           FROM query_terms term
                           WHERE lower(page.title || ' ' || page.path || ' ' || page.markdown)
                                 LIKE ('%' || term.term || '%')
                       ), 0) AS lexical_score
                FROM agent_memory_wiki_pages page
                WHERE page.owner_user_id = @owner_user_id
                  AND page.agent_id = @agent_id
            )
            SELECT id, path, title, markdown, created_at, updated_at
            FROM scored
            WHERE lexical_score > 0
            ORDER BY lexical_score DESC, updated_at DESC, path, id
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
                markdown.Length <= MemoryWikiValidation.MaxSnippetLength
                    ? markdown
                    : markdown[..MemoryWikiValidation.MaxSnippetLength],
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
        return await GetSingleAsync(
            sql, ownerUserId, agentId, "path", path, cancellationToken);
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
        return await GetSingleAsync(
            sql, ownerUserId, agentId, "id", id, cancellationToken);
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

    private async Task<WikiPage?> GetSingleAsync(
        string sql,
        Guid ownerUserId,
        Guid agentId,
        string selectorName,
        object selectorValue,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue(selectorName, selectorValue);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPage(reader) : null;
    }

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
            INSERT INTO memory_write_candidates (
                id, owner_user_id, agent_id, content, content_hash)
            SELECT gen_random_uuid(), @owner_user_id, @agent_id, @content, @content_hash
            FROM agents
            WHERE id = @agent_id AND owner_user_id = @owner_user_id
            ON CONFLICT (
                owner_user_id,
                agent_id,
                content_hash)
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
        command.Parameters.AddWithValue(
            "content_hash", NpgsqlDbType.Bytea,
            SHA256.HashData(Encoding.UTF8.GetBytes(content)));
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
        await using var command = new NpgsqlCommand("""
            UPDATE memory_write_candidates
            SET status = 'curated', locked_at = NULL, lease_id = NULL,
                last_error = NULL, updated_at = clock_timestamp()
            WHERE id = @id AND status = 'processing' AND lease_id = @lease_id;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("lease_id", leaseId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<MemoryWriteStatus?> GetStatusAsync(
        Guid ownerUserId,
        Guid agentId,
        Guid candidateId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id, content, status, attempts, created_at, updated_at, last_error
            FROM memory_write_candidates
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id;
            """, connection);
        command.Parameters.AddWithValue("id", candidateId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new MemoryWriteStatus(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
            reader.GetDateTime(4), reader.GetDateTime(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    internal async Task<IReadOnlyList<StoredMemorySearchResult>> SearchAsync(
        Guid ownerUserId,
        Guid agentId,
        string query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            WITH query_terms AS (
                SELECT DISTINCT term
                FROM regexp_split_to_table(lower(@query), '[^[:alnum:]]+') AS term
                WHERE char_length(term) >= 2
                ORDER BY term
                LIMIT 32
            ), scored AS (
                SELECT stored.id, stored.content, stored.updated_at,
                       COALESCE((
                           SELECT count(*)::double precision
                                  / NULLIF((SELECT count(*) FROM query_terms), 0)
                           FROM query_terms term
                           WHERE lower(stored.content) LIKE ('%' || term.term || '%')
                       ), 0) AS lexical_score
                FROM memory_write_candidates stored
                WHERE stored.owner_user_id = @owner_user_id
                  AND stored.agent_id = @agent_id
            )
            SELECT id, content
            FROM scored
            WHERE lexical_score > 0
            ORDER BY lexical_score DESC, updated_at DESC, id
            LIMIT @limit;
            """;
        var results = new List<StoredMemorySearchResult>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new StoredMemorySearchResult(reader.GetGuid(0), reader.GetString(1)));
        return results;
    }

    internal async Task<bool> ApplyAndCompleteAsync(
        IReadOnlyList<MemoryWriteCandidate> candidates,
        IReadOnlyList<CuratorUpsert> operations,
        IReadOnlyList<ContextPage> suppliedContext,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0) return true;
        if (!TryGetBatchScope(candidates, out var first, out var ids)) return false;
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
            UPDATE memory_write_candidates
            SET status = 'curated', locked_at = NULL, lease_id = NULL,
                last_error = NULL, updated_at = clock_timestamp()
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
        if (!TryGetBatchScope(candidates, out var first, out var ids)) return false;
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

    private static bool TryGetBatchScope(
        IReadOnlyList<MemoryWriteCandidate> candidates,
        out MemoryWriteCandidate first,
        out Guid[] ids)
    {
        var scope = candidates[0];
        first = scope;
        ids = candidates.Select(candidate => candidate.Id).ToArray();
        return ids.Distinct().Count() == candidates.Count
            && candidates.All(candidate => candidate.OwnerUserId == scope.OwnerUserId
                && candidate.AgentId == scope.AgentId && candidate.LeaseId == scope.LeaseId);
    }

    internal sealed record QueuedMemoryWrite(Guid Id, DateTime CreatedAt);
    internal sealed record MemoryWriteStatus(
        Guid Id, string Content, string Status, int Attempts, DateTime CreatedAt, DateTime UpdatedAt,
        string? LastError);
    internal sealed record StoredMemorySearchResult(Guid Id, string Content);
    internal sealed record MemoryWriteCandidate(
        Guid Id, Guid OwnerUserId, Guid AgentId, string Content, int Attempts,
        DateTime AvailableAt, DateTime CreatedAt, Guid LeaseId);
    internal sealed record ContextPage(string Path, Guid Id, DateTime UpdatedAt);
    internal sealed record CuratorUpsert(
        string Path, string Title, string Markdown, Guid? ExistingPageId, DateTime? ExistingUpdatedAt);
}
