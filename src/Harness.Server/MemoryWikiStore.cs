using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

internal sealed partial class MemoryWikiStore
{
    private readonly string _connectionString;

    internal MemoryWikiStore(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    }

    internal MemoryWikiStore(string connectionString) => _connectionString = connectionString;

    // Recall both sources in one database snapshot: curation replaces an explicit
    // candidate with wiki content atomically, so separate reads can miss both.
    internal async Task<IReadOnlyList<StoredMemorySearchResult>> SearchRecallAsync(
        Guid ownerUserId,
        Guid agentId,
        string query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MemoryTools.MaxLimit)
            throw new ArgumentOutOfRangeException(nameof(limit));
        const string sql = """
            WITH query_terms AS (
                SELECT DISTINCT term
                FROM regexp_split_to_table(lower(@query), '[^[:alnum:]]+') AS term
                WHERE char_length(term) >= 2
                ORDER BY term
                LIMIT 32
            ), memories AS (
                SELECT id, markdown AS content, updated_at,
                       title || ' ' || path || ' ' || markdown AS searchable,
                       (lower(title)=lower(@query) OR lower(path)=lower(@query)) AS exact_topic,
                       title || ' ' || path AS topic
                FROM agent_memory_wiki_pages
                WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
                UNION ALL
                SELECT stored.id, stored.content, stored.updated_at, stored.content, false, ''
                FROM memory_write_candidates stored
                WHERE stored.owner_user_id = @owner_user_id AND stored.agent_id = @agent_id
                  AND stored.origin = 'explicit' AND stored.action = 'remember'
                  AND stored.status IN ('pending', 'processing', 'failed')
                  AND NOT EXISTS (
                      SELECT 1 FROM agent_memory_recall_suppressions suppression
                      WHERE suppression.owner_user_id = stored.owner_user_id
                        AND suppression.agent_id = stored.agent_id
                        AND suppression.memory_id = stored.id)
            ), scored AS (
                SELECT id, content, updated_at, exact_topic,
                       (SELECT count(*) FROM query_terms WHERE strpos(lower(topic),term)>0) AS topic_terms,
                       (SELECT count(*) FROM query_terms term
                        WHERE lower(searchable) LIKE ('%' || term.term || '%')) AS matched_terms
                FROM memories
            )
            SELECT id, content
            FROM (
                SELECT DISTINCT ON (content COLLATE "C") id, content, exact_topic, topic_terms, matched_terms, updated_at
                FROM scored WHERE matched_terms > 0 OR exact_topic
                ORDER BY content COLLATE "C", exact_topic DESC, topic_terms DESC, matched_terms DESC, updated_at DESC, id
            ) distinct_bodies
            ORDER BY exact_topic DESC, topic_terms DESC, matched_terms DESC, updated_at DESC, id
            LIMIT @limit;
            """;
        // Every row has the same query-term denominator, so counting matched terms
        // preserves the existing lexical ranking without repeated division.
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("limit", limit);
        var results = new List<StoredMemorySearchResult>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new StoredMemorySearchResult(reader.GetGuid(0), reader.GetString(1)));
        return results;
    }

    internal async Task<IReadOnlyList<StoredMemorySearchResult>> SearchAsync(
        Guid ownerUserId,
        Guid agentId,
        string query,
        int limit,
        CancellationToken cancellationToken = default) =>
        (await SearchPagesAsync(ownerUserId, agentId, query, limit, cancellationToken))
        .Select(page => new StoredMemorySearchResult(page.Id, page.Markdown))
        .ToArray();

    internal async Task<IReadOnlyList<WikiPage>> SearchPagesAsync(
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
                       (lower(page.path)=lower(@query) OR lower(page.title)=lower(@query)) AS exact_topic,
                       (SELECT count(*) FROM query_terms term WHERE lower(page.title || ' ' || page.path)
                           LIKE ('%' || term.term || '%')) AS topic_terms,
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
            SELECT id, path, title, markdown, created_at, updated_at, revision
            FROM scored
            WHERE lexical_score > 0 OR exact_topic
            ORDER BY exact_topic DESC, topic_terms DESC, lexical_score DESC, updated_at DESC, path, id
            LIMIT @limit;
            """;
        var results = new List<WikiPage>();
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
            results.Add(ReadPage(reader));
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
            SELECT id, path, title, markdown, created_at, updated_at, revision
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
            SELECT id, path, title, markdown, created_at, updated_at, revision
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
            SELECT id, path, title, markdown, created_at, updated_at, revision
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
            RETURNING id, path, title, markdown, created_at, updated_at, revision;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await MemoryWikiEditorial.AcquireAsync(connection, transaction, ownerUserId, agentId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("path", path);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("markdown", markdown);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Memory Wiki is unavailable for this agent.");
        var page = ReadPage(reader);
        await reader.DisposeAsync();
        await transaction.CommitAsync(cancellationToken);
        return page;
    }

    private static WikiPage ReadPage(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.GetDateTime(4), reader.GetDateTime(5), reader.GetInt64(6));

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

    internal sealed record WikiPage(
        Guid Id, string Path, string Title, string Markdown, DateTime CreatedAt,
        DateTime UpdatedAt, long Revision = 0);
}

internal sealed partial class MemoryEditQueue
{
    private readonly string _connectionString;

    private readonly MemoryWikiWakeSignal? _wake;

    internal MemoryEditQueue(IConfiguration configuration, MemoryWikiWakeSignal? wake = null)
    {
        _wake = wake;
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    }

    internal MemoryEditQueue(string connectionString) => _connectionString = connectionString;

    internal async Task<QueuedMemoryEdit> EnqueueAsync(
        Guid ownerUserId,
        Guid agentId,
        MemoryEditAction action,
        string content,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO memory_write_candidates (
                id, owner_user_id, agent_id, action, content, content_hash,
                origin, effective_at, evidence_message_ids)
            SELECT gen_random_uuid(), @owner_user_id, @agent_id, @action, @content, @content_hash,
                   'explicit', clock_timestamp(), ARRAY[]::uuid[]
            FROM agents
            WHERE id = @agent_id AND owner_user_id = @owner_user_id
            ON CONFLICT (
                owner_user_id,
                agent_id,
                origin,
                action,
                content_hash)
                WHERE status IN ('pending', 'processing') AND origin='explicit'
            DO UPDATE SET id = memory_write_candidates.id
            RETURNING id, action, content, status;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("action", action.ToContractValue());
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue(
            "content_hash", NpgsqlDbType.Bytea,
            SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Memory edits are unavailable for this agent.");
        if (!string.Equals(reader.GetString(1), action.ToContractValue(), StringComparison.Ordinal)
            || !string.Equals(reader.GetString(2), content, StringComparison.Ordinal))
            throw new InvalidOperationException("Memory edit identity conflicted.");
        var receipt = new QueuedMemoryEdit(reader.GetGuid(0), reader.GetString(3));
        // ExecuteReader may not have consumed the command's completion message.
        // Publish the hint only after the durable autocommit command is drained.
        await reader.DisposeAsync();
        _wake?.Signal();
        return receipt;
    }

    internal async Task<IReadOnlyList<MemoryEditRequest>> ClaimBatchAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        // A retrying earlier edit must not be overtaken by a later opposite edit.
        // Lock the owning agent only for this claim, never over provider work.
        // NO KEY UPDATE serializes claimers without blocking normal FK readers.
        const string selectScopeSql = """
            SELECT agent.owner_user_id, agent.id
            FROM agents agent
            CROSS JOIN LATERAL (
                SELECT queued.origin, queued.created_at, queued.effective_at, queued.id,
                       queued.status, queued.available_at, queued.locked_at
                FROM memory_write_candidates queued
                WHERE queued.owner_user_id=agent.owner_user_id AND queued.agent_id=agent.id
                  AND queued.status IN ('pending','processing')
                ORDER BY (queued.origin='explicit') DESC,
                         CASE WHEN queued.origin='explicit' THEN queued.created_at ELSE queued.effective_at END,
                         queued.created_at, queued.id
                LIMIT 1
            ) head
            WHERE ((head.status='pending' AND head.available_at <= statement_timestamp())
                OR (head.status='processing' AND head.locked_at < statement_timestamp() - interval '30 minutes'))
              AND NOT EXISTS (
                  SELECT 1 FROM memory_write_candidates active
                  WHERE active.owner_user_id=agent.owner_user_id AND active.agent_id=agent.id
                    AND active.status='processing'
                    AND active.locked_at >= statement_timestamp() - interval '30 minutes')
            ORDER BY (head.origin='explicit') DESC,
                     CASE WHEN head.origin='explicit' THEN head.created_at ELSE head.effective_at END,
                     head.created_at, head.id
            FOR NO KEY UPDATE OF agent SKIP LOCKED
            LIMIT 1;
            """;
        const string claimSql = """
            WITH ordered AS (
                SELECT queued.id, queued.origin, queued.created_at, queued.effective_at,
                       ((queued.status='pending' AND queued.available_at <= statement_timestamp())
                        OR (queued.status='processing'
                            AND queued.locked_at < statement_timestamp() - interval '30 minutes')) AS ready
                FROM memory_write_candidates queued
                WHERE queued.owner_user_id=@owner_user_id AND queued.agent_id=@agent_id
                  AND queued.status IN ('pending','processing')
                  AND NOT EXISTS (
                      SELECT 1 FROM memory_write_candidates active
                      WHERE active.owner_user_id=@owner_user_id AND active.agent_id=@agent_id
                        AND active.status='processing'
                        AND active.locked_at >= statement_timestamp() - interval '30 minutes')
                ORDER BY (queued.origin='explicit') DESC,
                         CASE WHEN queued.origin='explicit' THEN queued.created_at ELSE queued.effective_at END,
                         queued.created_at, queued.id
                LIMIT @limit
            ), ready_prefix AS (
                SELECT id, bool_and(ready) OVER (
                    ORDER BY (origin='explicit') DESC,
                             CASE WHEN origin='explicit' THEN created_at ELSE effective_at END,
                             created_at, id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS ready
                FROM ordered
            ), requests AS (
                SELECT queued.id
                FROM memory_write_candidates queued JOIN ready_prefix prefix ON prefix.id=queued.id
                WHERE prefix.ready AND queued.owner_user_id=@owner_user_id AND queued.agent_id=@agent_id
                  AND ((queued.status='pending' AND queued.available_at <= statement_timestamp())
                    OR (queued.status='processing'
                        AND queued.locked_at < statement_timestamp() - interval '30 minutes'))
                ORDER BY (queued.origin='explicit') DESC,
                         CASE WHEN queued.origin='explicit' THEN queued.created_at ELSE queued.effective_at END,
                         queued.created_at, queued.id
                FOR UPDATE OF queued
            )
            UPDATE memory_write_candidates queued
            SET status='processing', locked_at=clock_timestamp(), lease_id=@lease_id,
                updated_at=clock_timestamp()
            FROM requests
            WHERE queued.id=requests.id
            RETURNING queued.id, queued.owner_user_id, queued.agent_id,
                      queued.action, queued.content, queued.attempts, queued.available_at,
                      queued.created_at, queued.lease_id, queued.origin,
                      queued.effective_at, queued.evidence_message_ids;
            """;
        var results = new List<MemoryEditRequest>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid owner;
        Guid agent;
        await using (var select = new NpgsqlCommand(selectScopeSql, connection, transaction))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return results;
            owner = reader.GetGuid(0);
            agent = reader.GetGuid(1);
        }
        // Revoke expired ownership before starting a different batch. Otherwise
        // newly queued explicit work could outrank an expired Dream batch while
        // that old worker still retains a lease capable of committing later.
        await using (var expire = new NpgsqlCommand("""
            UPDATE memory_write_candidates
            SET status='pending', locked_at=NULL, lease_id=NULL,
                available_at=clock_timestamp(), updated_at=clock_timestamp()
            WHERE owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND status='processing'
              AND locked_at < statement_timestamp() - interval '30 minutes';
            """, connection, transaction))
        {
            expire.Parameters.AddWithValue("owner_user_id", owner);
            expire.Parameters.AddWithValue("agent_id", agent);
            await expire.ExecuteNonQueryAsync(cancellationToken);
        }
        // Fresh read-committed snapshot after the scope lock/expiry step. A
        // concurrently renewed old lease still blocks this scope. Only the
        // contiguous ready prefix can advance; retrying rows are not skipped.
        await using (var command = new NpgsqlCommand(claimSql, connection, transaction))
        {
            command.Parameters.AddWithValue("owner_user_id", owner);
            command.Parameters.AddWithValue("agent_id", agent);
            command.Parameters.AddWithValue("lease_id", Guid.NewGuid());
            command.Parameters.AddWithValue("limit", limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(new MemoryEditRequest(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                    ParseStoredAction(reader.GetString(3)), reader.GetString(4),
                    reader.GetInt32(5), reader.GetDateTime(6), reader.GetDateTime(7), reader.GetGuid(8),
                    ParseStoredOrigin(reader.GetString(9)), reader.GetDateTime(10),
                    reader.GetFieldValue<Guid[]>(11)));
            }
        }
        await transaction.CommitAsync(cancellationToken);
        // Admission prioritizes intentional requests; in the model sequence,
        // admitted explicit edits are the final authority over dreamed material.
        return results.OrderBy(item => item.Origin == MemoryEditOrigin.Explicit)
            .ThenBy(item => item.Origin == MemoryEditOrigin.Explicit ? item.CreatedAt : item.EffectiveAt)
            .ThenBy(item => item.CreatedAt).ThenBy(item => item.Id).ToArray();
    }

    internal async Task<MemoryWriteReceipt?> GetReceiptAsync(
        Guid ownerUserId,
        Guid agentId,
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT candidate.id, candidate.action, candidate.status,
                   suppression.memory_id IS NOT NULL,
                   CASE WHEN candidate.action = 'remember'
                             AND candidate.status IN ('pending', 'processing', 'failed')
                             AND suppression.memory_id IS NULL
                        THEN candidate.content ELSE NULL END
            FROM memory_write_candidates candidate
            LEFT JOIN agent_memory_recall_suppressions suppression
              ON suppression.owner_user_id = candidate.owner_user_id
             AND suppression.agent_id = candidate.agent_id
             AND suppression.memory_id = candidate.id
            WHERE candidate.id = @id AND candidate.owner_user_id = @owner_user_id
              AND candidate.agent_id = @agent_id AND candidate.origin = 'explicit';
            """, connection);
        command.Parameters.AddWithValue("id", requestId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new MemoryWriteReceipt(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
            reader.GetBoolean(3), reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    internal sealed record MemoryWriteReceipt(
        Guid Id, string Action, string CurationStatus, bool RecallSuppressed, string? Content);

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
                  AND stored.action = 'remember'
                  AND stored.origin = 'explicit'
                  AND stored.status IN ('pending', 'processing', 'failed')
                  AND NOT EXISTS (
                      SELECT 1
                      FROM agent_memory_recall_suppressions suppression
                      WHERE suppression.owner_user_id = stored.owner_user_id
                        AND suppression.agent_id = stored.agent_id
                        AND suppression.memory_id = stored.id)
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

    // Explicit remembering commits before acknowledgement; curator failure must not
    // remove that durable fallback. Curated and suppressed requests are excluded so
    // discarded or obsolete source material cannot resurface after reconciliation.
    internal async Task<IReadOnlyList<RecentMemory>> ListRecentAsync(
        Guid ownerUserId, Guid agentId, int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MemoryTools.MaxLimit)
            throw new ArgumentOutOfRangeException(nameof(limit));
        const string sql = """
            SELECT id, left(content, @snippet_length), updated_at, curation_status FROM (
                SELECT id, markdown AS content, updated_at, 'curated' AS curation_status
                FROM agent_memory_wiki_pages
                WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
                UNION ALL
                SELECT stored.id, stored.content, stored.updated_at, stored.status
                FROM memory_write_candidates stored
                WHERE stored.owner_user_id = @owner_user_id AND stored.agent_id = @agent_id
                  AND stored.origin = 'explicit' AND stored.action = 'remember'
                  AND stored.status IN ('pending', 'processing', 'failed')
                  AND NOT EXISTS (
                      SELECT 1 FROM agent_memory_recall_suppressions suppression
                      WHERE suppression.owner_user_id = stored.owner_user_id
                        AND suppression.agent_id = stored.agent_id
                        AND suppression.memory_id = stored.id)
            ) memories
            ORDER BY updated_at DESC, id
            LIMIT @limit;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("limit", limit);
        var results = new List<RecentMemory>(limit);
        command.Parameters.AddWithValue("snippet_length", MemoryTools.MaxSnippetLength);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new RecentMemory(reader.GetGuid(0), reader.GetString(1),
                reader.GetDateTime(2), reader.GetString(3)));
        return results;
    }

    internal sealed record RecentMemory(Guid Id, string Content, DateTime UpdatedAt, string CurationStatus);

    internal async Task<bool> ApplyAndCompleteAsync(
        IReadOnlyList<MemoryEditRequest> requests,
        IReadOnlyList<CuratorPageOperation> operations,
        IReadOnlyList<ContextPage> suppliedContext,
        IReadOnlyList<Guid> suppressedMemoryIds,
        IReadOnlyList<ContextMemory> suppliedMemories,
        CancellationToken cancellationToken = default,
        IReadOnlyList<WikiRequestOutcome>? outcomes = null)
    {
        if (requests.Count == 0) return true;
        if (!TryGetBatchScope(requests, out var first, out var ids)) return false;
        if (outcomes is not null)
            MemoryWikiEditorial.ValidateOutcomes(requests, new(operations, suppressedMemoryIds) { Outcomes = outcomes }, suppliedContext);
        if (suppliedContext.Select(page => page.Path).Distinct(StringComparer.Ordinal).Count() != suppliedContext.Count
            || suppliedContext.Select(page => page.Id).Distinct().Count() != suppliedContext.Count
            || suppliedMemories.Select(memory => memory.Id).Distinct().Count() != suppliedMemories.Count)
            return false;
        var contextByPath = suppliedContext.ToDictionary(page => page.Path, StringComparer.Ordinal);
        var suppliedMemoryIds = suppliedMemories.Select(memory => memory.Id).ToHashSet();
        if (suppressedMemoryIds.Count != suppressedMemoryIds.Distinct().Count()
            || suppressedMemoryIds.Any(id => !suppliedMemoryIds.Contains(id))
            || (suppressedMemoryIds.Count > 0 && requests.All(request =>
                request.Action == MemoryEditAction.Remember))) return false;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Source corrections lock message rows before invalidating dreamed
        // candidates. Acquire source-message read locks before the candidate
        // lease, rather than invert that order while checking suppression proof.
        var remainingMemories = suppliedMemories.ToDictionary(memory => memory.Id);
        await using (var sources = new NpgsqlCommand("""
            SELECT message.id, message.content
            FROM messages message JOIN conversations conversation ON conversation.id=message.conversation_id
            WHERE message.id=ANY(@memory_ids) AND message.owner_user_id=@owner_user_id
              AND conversation.owner_user_id=@owner_user_id AND conversation.agent_id=@agent_id
              AND message.role IN ('user','assistant')
            ORDER BY message.id
            FOR SHARE OF message;
            """, connection, transaction))
        {
            sources.Parameters.AddWithValue("memory_ids", suppliedMemoryIds.ToArray());
            sources.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
            sources.Parameters.AddWithValue("agent_id", first.AgentId);
            await using var reader = await sources.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                if (!remainingMemories.Remove(id, out var expected)
                    || !string.Equals(reader.GetString(1), expected.Content, StringComparison.Ordinal)) return false;
            }
        }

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
            if (leasedCount != requests.Count)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await using (var candidates = new NpgsqlCommand("""
            SELECT id, content FROM memory_write_candidates
            WHERE id=ANY(@memory_ids) AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND origin='explicit' AND action='remember'
            ORDER BY id FOR SHARE;
            """, connection, transaction))
        {
            candidates.Parameters.AddWithValue("memory_ids", remainingMemories.Keys.ToArray());
            candidates.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
            candidates.Parameters.AddWithValue("agent_id", first.AgentId);
            await using var reader = await candidates.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                if (!remainingMemories.Remove(id, out var expected)
                    || !string.Equals(reader.GetString(1), expected.Content, StringComparison.Ordinal)) return false;
            }
        }
        if (remainingMemories.Count != 0) return false;

        await MemoryWikiEditorial.AcquireAsync(connection, transaction, first.OwnerUserId, first.AgentId, cancellationToken);
        await MemoryWikiEditorial.ValidateFinalAsync(connection, transaction, first.OwnerUserId, first.AgentId,
            operations, requests.Any(request => request.Action == MemoryEditAction.Forget), cancellationToken);

        // A new page or a no-op can depend on any supplied existing page, not
        // just the path being mutated. Keep that bounded evidence current until
        // the candidate completion and all page/suppression writes commit.
        await using (var pages = new NpgsqlCommand("""
            SELECT id, path, updated_at FROM agent_memory_wiki_pages
            WHERE id=ANY(@page_ids) AND owner_user_id=@owner_user_id AND agent_id=@agent_id
            ORDER BY path, id FOR UPDATE;
            """, connection, transaction))
        {
            pages.Parameters.AddWithValue("page_ids", suppliedContext.Select(page => page.Id).ToArray());
            pages.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
            pages.Parameters.AddWithValue("agent_id", first.AgentId);
            var matched = 0;
            await using var reader = await pages.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!contextByPath.TryGetValue(reader.GetString(1), out var expected)
                    || reader.GetGuid(0) != expected.Id || reader.GetDateTime(2) != expected.UpdatedAt) return false;
                matched++;
            }
            if (matched != suppliedContext.Count) return false;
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
            var validNew = operation.Action == CuratorPageAction.Upsert
                && !currentId.HasValue && observed is null && !operationClaimsExisting;
            if (!validExisting && !validNew)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            var writeSql = operation.Action == CuratorPageAction.Delete ? """
                DELETE FROM agent_memory_wiki_pages
                WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id AND path = @path
                  AND id = @existing_page_id AND updated_at = @existing_updated_at;
                """ : validExisting ? """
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
            if (operation.Action == CuratorPageAction.Upsert)
            {
                write.Parameters.AddWithValue("title", operation.Title!);
                write.Parameters.AddWithValue("markdown", operation.Markdown!);
            }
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

        if (suppressedMemoryIds.Count > 0)
        {
            var retractionRequestId = requests.Last(request =>
                request.Action is MemoryEditAction.Revise or MemoryEditAction.Forget).Id;
            await using var suppress = new NpgsqlCommand("""
                INSERT INTO agent_memory_recall_suppressions (
                    owner_user_id, agent_id, memory_id, request_id)
                SELECT @owner_user_id, @agent_id, supplied.memory_id, @request_id
                FROM unnest(@memory_ids) AS supplied(memory_id)
                ON CONFLICT (owner_user_id, agent_id, memory_id) DO NOTHING;
                """, connection, transaction);
            suppress.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
            suppress.Parameters.AddWithValue("agent_id", first.AgentId);
            suppress.Parameters.AddWithValue("memory_ids", suppressedMemoryIds.ToArray());
            suppress.Parameters.AddWithValue("request_id", retractionRequestId);
            await suppress.ExecuteNonQueryAsync(cancellationToken);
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
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != requests.Count)
                throw new InvalidOperationException("Memory curator lease changed before completion.");
        }
        if (outcomes is not null)
            foreach (var outcome in outcomes)
            {
                await using var receipt = new NpgsqlCommand("""
                    UPDATE memory_write_candidates SET curation_outcome=@outcome
                    WHERE id=@id AND owner_user_id=@owner AND agent_id=@agent AND status='curated';
                    """, connection, transaction);
                receipt.Parameters.AddWithValue("id", outcome.RequestId);
                receipt.Parameters.AddWithValue("owner", first.OwnerUserId); receipt.Parameters.AddWithValue("agent", first.AgentId);
                receipt.Parameters.AddWithValue("outcome", NpgsqlDbType.Jsonb, System.Text.Json.JsonSerializer.Serialize(outcome, MemoryWikiEditorial.Json));
                if (await receipt.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new InvalidOperationException("Memory curation outcome ownership changed.");
            }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal Task<bool> RetryBatchAsync(
        IReadOnlyList<MemoryEditRequest> requests,
        string error,
        CancellationToken cancellationToken = default) =>
        TransitionBatchAsync(requests, error, """
            UPDATE memory_write_candidates
            SET status = 'pending', attempts = attempts + 1,
                available_at = clock_timestamp()
                    + make_interval(secs => LEAST(900, (attempts + 1) * 30)),
                locked_at = NULL, lease_id = NULL,
                last_error = @error, updated_at = clock_timestamp()
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    internal Task<bool> RetryOrFailBatchAsync(
        IReadOnlyList<MemoryEditRequest> requests,
        string error,
        int maximumAttempts,
        CancellationToken cancellationToken = default)
    {
        if (maximumAttempts < 1) return Task.FromResult(false);
        return TransitionBatchAsync(requests, error, """
            WITH threshold AS (
                SELECT COALESCE(max(attempts), 0) + 1 >= @maximum_attempts AS terminal
                FROM memory_write_candidates
                WHERE id=ANY(@ids) AND owner_user_id=@owner_user_id
                  AND agent_id=@agent_id AND status='processing' AND lease_id=@lease_id
            )
            UPDATE memory_write_candidates candidate
            SET status=CASE WHEN threshold.terminal THEN 'failed' ELSE 'pending' END,
                attempts=candidate.attempts + 1,
                available_at=CASE WHEN threshold.terminal THEN candidate.available_at
                    ELSE clock_timestamp() + make_interval(
                        secs => LEAST(900, (candidate.attempts + 1) * 30)) END,
                locked_at=NULL, lease_id=NULL, last_error=@error,
                updated_at=clock_timestamp()
            FROM threshold
            WHERE candidate.id=ANY(@ids) AND candidate.owner_user_id=@owner_user_id
              AND candidate.agent_id=@agent_id AND candidate.status='processing'
              AND candidate.lease_id=@lease_id;
            """, cancellationToken, maximumAttempts);
    }

    // Environmental provider unavailability is not evidence about the requests,
    // so it never consumes or reaches the terminal attempt budget. Its separate
    // counter drives the same capped 30-second-step backoff (at most 900 s), so
    // an outage of any length becomes one cheap retry per head per 15 minutes.
    internal Task<bool> DeferUnavailableBatchAsync(
        IReadOnlyList<MemoryEditRequest> requests,
        string error,
        CancellationToken cancellationToken = default) =>
        TransitionBatchAsync(requests, error, """
            UPDATE memory_write_candidates
            SET status = 'pending',
                unavailable_attempts = LEAST(unavailable_attempts, 2147483646) + 1,
                available_at = clock_timestamp()
                    + make_interval(secs => LEAST(900, (unavailable_attempts::bigint + 1) * 30)),
                locked_at = NULL, lease_id = NULL,
                last_error = @error, updated_at = clock_timestamp()
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    internal Task<bool> ReleaseBatchAsync(
        IReadOnlyList<MemoryEditRequest> requests,
        CancellationToken cancellationToken = default) =>
        TransitionBatchAsync(requests, null, """
            UPDATE memory_write_candidates
            SET status = 'pending', locked_at = NULL, lease_id = NULL,
                available_at = clock_timestamp(), updated_at = clock_timestamp()
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    // Provider-load deferral is not evidence about the requests either: the whole
    // lease returns to pending for a later recheck without an attempt or an error.
    internal Task<bool> DeferBatchAsync(
        IReadOnlyList<MemoryEditRequest> requests,
        TimeSpan delay,
        CancellationToken cancellationToken = default) =>
        TransitionBatchAsync(requests, null, """
            UPDATE memory_write_candidates
            SET status = 'pending', locked_at = NULL, lease_id = NULL,
                available_at = clock_timestamp() + @delay, updated_at = clock_timestamp()
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken, delay: delay);

    internal Task<bool> FailBatchAsync(
        IReadOnlyList<MemoryEditRequest> requests,
        string error,
        CancellationToken cancellationToken = default) =>
        TransitionBatchAsync(requests, error, """
            UPDATE memory_write_candidates
            SET status = 'failed', attempts = attempts + 1,
                locked_at = NULL, lease_id = NULL,
                last_error = @error, updated_at = clock_timestamp()
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    private async Task<bool> TransitionBatchAsync(
        IReadOnlyList<MemoryEditRequest> requests,
        string? error,
        string sql,
        CancellationToken cancellationToken,
        int? maximumAttempts = null,
        TimeSpan? delay = null)
    {
        if (requests.Count == 0) return true;
        if (!TryGetBatchScope(requests, out var first, out var ids)) return false;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ids", ids);
        command.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", first.AgentId);
        command.Parameters.AddWithValue("lease_id", first.LeaseId);
        if (maximumAttempts is not null)
            command.Parameters.AddWithValue("maximum_attempts", maximumAttempts.Value);
        if (delay is not null)
            command.Parameters.AddWithValue("delay", delay.Value);
        if (error is not null)
            command.Parameters.AddWithValue("error", TextBounds.BoundDiagnostic(error, 1_000));
        var transitioned = await command.ExecuteNonQueryAsync(cancellationToken);
        if (transitioned != requests.Count)
        {
            // Page invalidation may legitimately delete one dreamed member of an
            // in-flight curator batch. Transition every surviving member together,
            // but still reject a genuinely stale or partially stolen lease.
            await using var remaining = new NpgsqlCommand("""
                SELECT count(*) FROM memory_write_candidates WHERE id=ANY(@ids);
                """, connection, transaction);
            remaining.Parameters.AddWithValue("ids", ids);
            var existing = (long)(await remaining.ExecuteScalarAsync(cancellationToken))!;
            if (transitioned == 0 || existing != transitioned)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static bool TryGetBatchScope(
        IReadOnlyList<MemoryEditRequest> requests,
        out MemoryEditRequest first,
        out Guid[] ids)
    {
        var scope = requests[0];
        first = scope;
        ids = requests.Select(request => request.Id).ToArray();
        return ids.Distinct().Count() == requests.Count
            && requests.All(request => request.OwnerUserId == scope.OwnerUserId
                && request.AgentId == scope.AgentId && request.LeaseId == scope.LeaseId);
    }

    private static MemoryEditAction ParseStoredAction(string value) =>
        MemoryEditActionExtensions.TryParse(value, out var action)
            ? action
            : throw new InvalidOperationException("Stored memory edit action was invalid.");

    private static MemoryEditOrigin ParseStoredOrigin(string value) => value switch
    {
        "explicit" => MemoryEditOrigin.Explicit,
        "dream" => MemoryEditOrigin.Dream,
        _ => throw new InvalidOperationException("Stored memory edit origin was invalid.")
    };

    internal sealed record QueuedMemoryEdit(Guid Id, string CurationStatus = "pending");
    internal sealed record MemoryEditRequest(
        Guid Id, Guid OwnerUserId, Guid AgentId, MemoryEditAction Action, string Content, int Attempts,
        DateTime AvailableAt, DateTime CreatedAt, Guid LeaseId,
        MemoryEditOrigin Origin = MemoryEditOrigin.Explicit,
        DateTime? EffectiveAtValue = null,
        IReadOnlyList<Guid>? EvidenceMessageIdsValue = null)
    {
        internal DateTime EffectiveAt => Origin == MemoryEditOrigin.Explicit
            ? CreatedAt
            : EffectiveAtValue ?? CreatedAt;
        internal IReadOnlyList<Guid> EvidenceMessageIds => EvidenceMessageIdsValue ?? [];
    }
    internal sealed record ContextPage(string Path, Guid Id, DateTime UpdatedAt);
    internal sealed record ContextMemory(Guid Id, string Content);
    internal sealed record CuratorPageOperation(
        CuratorPageAction Action, string Path, string? Title, string? Markdown,
        Guid? ExistingPageId, DateTime? ExistingUpdatedAt);
}

internal enum CuratorPageAction
{
    Upsert,
    Delete
}

internal enum MemoryEditOrigin
{
    Explicit,
    Dream
}

internal sealed record StoredMemorySearchResult(Guid Id, string Content);
