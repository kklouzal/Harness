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

    /// <summary>Saved-memory recall (<see cref="MemoryRecallSearch"/>) over this store's database.</summary>
    internal MemoryRecallSearch Recall => new(_connectionString);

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
                       (SELECT count(*) FROM query_terms term WHERE lowered.topic
                           LIKE ('%' || term.term || '%')) AS topic_terms,
                       COALESCE((
                           SELECT count(*)::double precision
                                  / NULLIF((SELECT count(*) FROM query_terms), 0)
                           FROM query_terms term
                           WHERE lowered.body LIKE ('%' || term.term || '%')
                       ), 0) AS lexical_score
                FROM agent_memory_wiki_pages page
                -- Lowercased once per page, not once per query term. OFFSET 0 keeps this a step of its own; without it
                -- the planner folds lower() back into every per-term comparison.
                CROSS JOIN LATERAL (SELECT lower(page.title || ' ' || page.path) AS topic,
                    lower(page.title || ' ' || page.path || ' ' || page.markdown) AS body OFFSET 0) lowered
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
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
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
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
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
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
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

    // The block provenance of these pages' current bodies (MemoryWikiProvenance.LoadAsync), for the change review's view.
    internal async Task<IReadOnlyDictionary<Guid, MemoryWikiProvenance.PageProvenance>> ProvenanceAsync(Guid ownerUserId, Guid agentId,
        IReadOnlyCollection<Guid> pageIds, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        return await MemoryWikiProvenance.LoadAsync(ownerDb.Connection, ownerDb.Transaction, ownerUserId, agentId, pageIds, cancellationToken);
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
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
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
    private readonly UserNotificationBroadcaster? _attention;

    internal MemoryEditQueue(IConfiguration configuration, MemoryWikiWakeSignal? wake = null, UserNotificationBroadcaster? attention = null)
    {
        _wake = wake;
        _attention = attention;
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
        QueuedMemoryEdit receipt;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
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
            receipt = new QueuedMemoryEdit(reader.GetGuid(0), reader.GetString(3));
        }
        // Publish the hints only after the durable statement has committed. A request active again supersedes its failed
        // copy in the attention summary (docs/notifications.md), whether the owner or the agent's memory_edit queued it.
        _wake?.Signal();
        _attention?.NotifyAttentionChanged(ownerUserId);
        return receipt;
    }

    private readonly OwnerRotation _claimRotation = new();

    internal async Task<IReadOnlyList<MemoryEditRequest>> ClaimBatchAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        return await _claimRotation.ClaimFirstAsync(
            _connectionString, (owner, token) => ClaimBatchAsync(owner, limit, token), cancellationToken) ?? [];
    }

    private async Task<IReadOnlyList<MemoryEditRequest>?> ClaimBatchAsync(
        Guid owner, int limit, CancellationToken cancellationToken)
    {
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
            WHERE agent.owner_user_id=@owner_user_id
              AND ((head.status='pending' AND head.available_at <= statement_timestamp())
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
                SELECT queued.id, queued.origin, queued.created_at, queued.effective_at, queued.action,
                       ((queued.status='pending' AND queued.available_at <= statement_timestamp())
                        OR (queued.status='processing'
                            AND queued.locked_at < statement_timestamp() - interval '30 minutes')) AS ready,
                       (queued.attempts > 0 OR queued.last_error IS NOT NULL
                        OR queued.curation_stage='change') AS tried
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
                SELECT id, bool_and(ready) OVER prefix
                           AND (row_number() OVER prefix = 1 OR NOT bool_or(tried) OVER prefix)
                           AND NOT (origin='dream'
                               AND bool_or(origin='explicit' AND action IN ('revise','forget')) OVER prefix) AS ready
                FROM ordered
                WINDOW prefix AS (
                    ORDER BY (origin='explicit') DESC,
                             CASE WHEN origin='explicit' THEN created_at ELSE effective_at END,
                             created_at, id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW)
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
                      queued.effective_at, queued.evidence_message_ids,
                      queued.authority, queued.curation_stage, queued.conflict_paths;
            """;
        var results = new List<MemoryEditRequest>();
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        Guid agent;
        await using (var select = new NpgsqlCommand(selectScopeSql, connection, transaction))
        {
            select.Parameters.AddWithValue("owner_user_id", owner);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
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
        // A request that has failed before (a counted attempt, or a recorded
        // error: one kept through a requeue, or a provider outage that returned
        // its lease) is claimed only as the head and alone, and ends the prefix
        // of the untried requests before it: a lease fails as a whole, so one
        // request the curator keeps rejecting would otherwise fail the requests
        // batched with it and be batched with them again. A nomination waiting
        // for its change review is claimed the same way, alone as the head, so
        // nothing after it starts first (design 7.2). A Dream nomination never
        // joins a batch holding an explicit revise or forget (K9): it must not
        // ride that request's revision authority.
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
                    reader.GetFieldValue<Guid[]>(11))
                {
                    Authority = reader.IsDBNull(12) ? null : reader.GetString(12),
                    ChangeStage = reader.GetString(13) == "change",
                    ConflictPaths = reader.IsDBNull(14) ? [] : reader.GetFieldValue<string[]>(14)
                });
            }
        }
        await transaction.CommitAsync(cancellationToken);
        if (results.Count == 0) return null;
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
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT candidate.id, candidate.action, candidate.status,
                   suppression.memory_id IS NOT NULL,
                   CASE WHEN candidate.status IN ('pending', 'processing', 'failed')
                             AND suppression.memory_id IS NULL
                        THEN candidate.content ELSE NULL END,
                   candidate.curation_outcome->>'status',
                   COALESCE(ARRAY(SELECT jsonb_array_elements_text(
                       CASE WHEN jsonb_typeof(candidate.curation_outcome->'pagePaths')='array'
                            THEN candidate.curation_outcome->'pagePaths' ELSE '[]'::jsonb END) LIMIT 8), ARRAY[]::text[]),
                   CASE WHEN candidate.status = 'failed'
                        THEN substring(candidate.last_error from '^([a-z][a-z_]{0,63})(?::|$)') ELSE NULL END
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
        MemoryWriteReceipt receipt;
        string[] paths;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            receipt = new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.GetBoolean(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), [], reader.IsDBNull(7) ? null : reader.GetString(7));
            paths = reader.GetFieldValue<string[]>(6);
        }
        if (paths.Length == 0) return receipt;
        await using var pageCommand = new NpgsqlCommand("""
            SELECT path, id, title, markdown, block_provenance::text
            FROM agent_memory_wiki_pages
            WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id AND path = ANY(@paths);
            """, connection);
        pageCommand.Parameters.AddWithValue("owner_user_id", ownerUserId);
        pageCommand.Parameters.AddWithValue("agent_id", agentId);
        pageCommand.Parameters.AddWithValue("paths", paths);
        var pages = new Dictionary<string, MemoryReceiptPage>(StringComparer.Ordinal);
        await using (var reader = await pageCommand.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var markdown = reader.GetString(3);
                var sources = MemoryWikiProvenance.Read(reader.IsDBNull(4) ? null : reader.GetString(4), markdown);
                var written = sources is null ? "" : string.Join('\n', MemoryWikiBlocks.Parse(markdown)
                    .Zip(sources).Where(block => block.Second.Request == requestId).Select(block => block.First.Text.Trim()));
                pages[reader.GetString(0)] = new(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), markdown,
                    written.Length == 0 ? null : written);
            }
        return receipt with { Pages = [.. paths.Select(path => pages.GetValueOrDefault(path) ?? new(path))] };
    }

    // Content: the submitted text until curation is done with it, unless recall of it is suppressed. Outcome and Pages: what
    // curation did with the request (the Wiki view's Applied / Already in the Wiki / Not kept) and the pages it named, as
    // they are now. ErrorCategory: the failure's category when the request failed.
    internal sealed record MemoryWriteReceipt(
        Guid Id, string Action, string CurationStatus, bool RecallSuppressed, string? Content,
        string? Outcome, IReadOnlyList<MemoryReceiptPage> Pages, string? ErrorCategory);

    // Written: the blocks this request wrote and the page still has; null when none are known. Only Path is set for a page
    // that no longer exists.
    internal sealed record MemoryReceiptPage(
        string Path, Guid? Id = null, string? Title = null, string? Markdown = null, string? Written = null);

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
                           WHERE lowered.content LIKE ('%' || term.term || '%')
                       ), 0) AS lexical_score
                FROM memory_write_candidates stored
                -- Lowercased once per memory (OFFSET 0: see SearchPagesAsync).
                CROSS JOIN LATERAL (SELECT lower(stored.content) AS content OFFSET 0) lowered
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
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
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
            SELECT id, left(content, @snippet_length), updated_at, curation_status, title, path FROM (
                SELECT id, markdown AS content, updated_at, 'curated' AS curation_status, title, path
                FROM agent_memory_wiki_pages
                WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
                UNION ALL
                SELECT stored.id, stored.content, stored.updated_at, stored.status, NULL, NULL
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
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("limit", limit);
        var results = new List<RecentMemory>(limit);
        command.Parameters.AddWithValue("snippet_length", MemoryTools.MaxSnippetLength);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new RecentMemory(reader.GetGuid(0), reader.GetString(1),
                reader.GetDateTime(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return results;
    }

    /// <summary>
    /// The user's corrections and removals (revise, forget) that curation has not applied yet, newest first: the memories
    /// still say what they change. Never one that curation finished, refused or failed.
    /// </summary>
    internal async Task<IReadOnlyList<WaitingChange>> ListWaitingChangesAsync(
        Guid ownerUserId, Guid agentId, int limit, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT action, left(content, 8000), created_at FROM memory_write_candidates
            WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id AND origin = 'explicit'
              AND action IN ('revise', 'forget') AND status IN ('pending', 'processing')
            ORDER BY created_at DESC, id LIMIT @limit;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("limit", limit);
        var changes = new List<WaitingChange>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            changes.Add(new(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2)));
        return changes;
    }

    internal sealed record WaitingChange(string Action, string Content, DateTime CreatedAt);

    // Title and Path: a Wiki page's; null for a saved memory still awaiting curation.
    internal sealed record RecentMemory(Guid Id, string Content, DateTime UpdatedAt, string CurationStatus,
        string? Title = null, string? Path = null);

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
            MemoryWikiEditorial.ValidateOutcomes(requests, new(operations, suppressedMemoryIds) { Outcomes = outcomes }, suppliedContext,
                recallSupplied: suppliedMemories.Count > 0);
        if (suppliedContext.Select(page => page.Path).Distinct(StringComparer.Ordinal).Count() != suppliedContext.Count
            || suppliedContext.Select(page => page.Id).Distinct().Count() != suppliedContext.Count
            || suppliedMemories.Select(memory => memory.Id).Distinct().Count() != suppliedMemories.Count)
            return false;
        var contextByPath = suppliedContext.ToDictionary(page => page.Path, StringComparer.Ordinal);
        var suppliedMemoryIds = suppliedMemories.Select(memory => memory.Id).ToHashSet();
        if (suppressedMemoryIds.Count != suppressedMemoryIds.Distinct().Count()
            || suppressedMemoryIds.Any(id => !suppliedMemoryIds.Contains(id))
            || (suppressedMemoryIds.Count > 0 && !requests.Any(MemoryCuratorChangeReview.MaySuppress))) return false;
        // A needs_change nomination writes nothing now: it stays pending, at its place in the order, for its change review.
        var waiting = (outcomes ?? []).Where(outcome => outcome.Status == "needs_change").ToDictionary(outcome => outcome.RequestId);
        var completed = ids.Where(id => !waiting.ContainsKey(id)).ToArray();
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, first.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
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

        // A nomination commits under the authority it was curated with (design 6, E25): its evidence messages are
        // read-locked, so a rewind or deletion waits for this transaction, and the class is computed again. Evidence
        // that changed while the model ran is a conflict; the retry curates with the class that holds then.
        var nominations = requests.Where(request => request.Action == MemoryEditAction.Nominate).ToArray();
        if (nominations.Length > 0)
        {
            await using var evidence = new NpgsqlCommand("""
                SELECT message.id FROM messages message
                WHERE message.id=ANY(@evidence) AND message.owner_user_id=@owner_user_id
                ORDER BY message.id
                FOR SHARE OF message;
                SELECT candidate.id, harness_memory_evidence_authority(
                    harness_memory_evidence_provenance(@owner_user_id, candidate.evidence_message_ids))
                FROM memory_write_candidates candidate
                WHERE candidate.id=ANY(@nominations) AND candidate.owner_user_id=@owner_user_id AND candidate.action='nominate';
                """, connection, transaction);
            evidence.Parameters.AddWithValue("evidence", nominations.SelectMany(request => request.EvidenceMessageIds).Distinct().ToArray());
            evidence.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
            evidence.Parameters.AddWithValue("nominations", nominations.Select(request => request.Id).ToArray());
            var live = new Dictionary<Guid, string>();
            await using (var reader = await evidence.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken)) { }
                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) live[reader.GetGuid(0)] = reader.GetString(1);
            }
            if (nominations.Any(request => !live.TryGetValue(request.Id, out var authority) || authority != request.Authority))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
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
        await MemoryWikiHistory.SetWriteContextAsync(connection, transaction,
            MemoryCuratorChangeReview.ModeOf(requests) == CuratorMode.Change ? WikiWriteCause.ChangeReview : WikiWriteCause.Curation,
            cancellationToken, ids);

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

        // Block provenance (MemoryWikiProvenance): each changed page's blocks as they are now, under the locks taken above;
        // its unchanged blocks keep their sources, and new or changed ones take the writer's.
        var priorProvenance = await MemoryWikiProvenance.LoadAsync(connection, transaction, first.OwnerUserId, first.AgentId,
            operations.Where(operation => operation.Action == CuratorPageAction.Upsert && operation.ExistingPageId.HasValue)
                .Select(operation => operation.ExistingPageId!.Value).ToArray(), cancellationToken);
        var writtenAt = DateTime.UtcNow;
        foreach (var operation in operations.OrderBy(operation => operation.Path, StringComparer.Ordinal))
        {
            // Row locks cannot protect a missing path: the editorial lock taken above (held by every
            // Wiki page writer of this agent) makes the existence check and insert/update atomic.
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
                SET title = @title, markdown = @markdown, block_provenance = @provenance::jsonb,
                    updated_at = GREATEST(clock_timestamp(), updated_at + interval '1 microsecond')
                WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id AND path = @path
                  AND id = @existing_page_id AND updated_at = @existing_updated_at;
                """ : """
                INSERT INTO agent_memory_wiki_pages (
                    id, owner_user_id, agent_id, path, title, markdown, block_provenance)
                VALUES (gen_random_uuid(), @owner_user_id, @agent_id, @path, @title, @markdown, @provenance::jsonb)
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
                var prior = validExisting && priorProvenance.TryGetValue(operation.ExistingPageId!.Value, out var page) ? page.Pairs : [];
                write.Parameters.AddWithValue("provenance", MemoryWikiProvenance.Serialize(MemoryWikiProvenance.Carry(prior, operation.Markdown!,
                    MemoryWikiProvenance.BatchWriter(requests, outcomes, operation.Path, writtenAt))));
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

        // A forget or a removal withdraws knowledge from the pages it changed or deleted: their stored versions are purged a
        // week later (owner decision 2026-11-15).
        if (requests.Any(request => request.Action == MemoryEditAction.Forget)
            || (outcomes ?? []).Any(outcome => outcome.Status == "removed"))
            await MemoryWikiHistory.MarkWithdrawnAsync(connection, transaction, first.OwnerUserId, first.AgentId,
                operations.Where(operation => operation.ExistingPageId.HasValue).Select(operation => operation.ExistingPageId!.Value).ToArray(),
                cancellationToken);

        if (suppressedMemoryIds.Count > 0)
        {
            var retractionRequestId = requests.Last(MemoryCuratorChangeReview.MaySuppress).Id;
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
            complete.Parameters.AddWithValue("ids", completed);
            complete.Parameters.AddWithValue("lease_id", first.LeaseId);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != completed.Length)
                throw new InvalidOperationException("Memory curator lease changed before completion.");
        }
        foreach (var (id, outcome) in waiting)
        {
            // Pending again without an attempt or a delay; the claim takes it alone as the ordered head (ClaimBatchAsync). A
            // nomination that conflicts only with a recall record names no page (NULL).
            await using var wait = new NpgsqlCommand("""
                UPDATE memory_write_candidates
                SET status='pending', curation_stage='change', conflict_paths=NULLIF(@paths, '{}'::text[]), locked_at=NULL, lease_id=NULL,
                    available_at=clock_timestamp(), last_error=NULL, updated_at=clock_timestamp()
                WHERE id=@id AND status='processing' AND lease_id=@lease_id AND action='nominate';
                """, connection, transaction);
            wait.Parameters.AddWithValue("id", id);
            wait.Parameters.AddWithValue("paths", outcome.PagePaths);
            wait.Parameters.AddWithValue("lease_id", first.LeaseId);
            if (await wait.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Memory curator lease changed before completion.");
        }
        if (outcomes is not null)
            foreach (var outcome in outcomes.Where(outcome => !waiting.ContainsKey(outcome.RequestId)))
            {
                // A nomination keeps the authority it was curated with: its evidence as it was then (design 6).
                await using var receipt = new NpgsqlCommand("""
                    UPDATE memory_write_candidates SET curation_outcome=@outcome,
                        authority=CASE WHEN action='nominate' THEN COALESCE(@authority, authority) ELSE authority END
                    WHERE id=@id AND owner_user_id=@owner AND agent_id=@agent AND status='curated';
                    """, connection, transaction);
                receipt.Parameters.AddWithValue("id", outcome.RequestId);
                receipt.Parameters.AddWithValue("owner", first.OwnerUserId); receipt.Parameters.AddWithValue("agent", first.AgentId);
                receipt.Parameters.AddWithValue("outcome", NpgsqlDbType.Jsonb, System.Text.Json.JsonSerializer.Serialize(outcome, MemoryWikiEditorial.Json));
                receipt.Parameters.Add(new NpgsqlParameter("authority", NpgsqlDbType.Text)
                { Value = (object?)requests.First(request => request.Id == outcome.RequestId).Authority ?? DBNull.Value });
                if (await receipt.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new InvalidOperationException("Memory curation outcome ownership changed.");
            }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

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
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, first.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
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
                SELECT count(*) FROM memory_write_candidates
                WHERE id=ANY(@ids) AND owner_user_id=@owner_user_id AND agent_id=@agent_id;
                """, connection, transaction);
            remaining.Parameters.AddWithValue("ids", ids);
            remaining.Parameters.AddWithValue("owner_user_id", first.OwnerUserId);
            remaining.Parameters.AddWithValue("agent_id", first.AgentId);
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

    // Only Core stores nominate (Dream stage 1); tool and API input never parses to it.
    private static MemoryEditAction ParseStoredAction(string value) =>
        value == "nominate" ? MemoryEditAction.Nominate
        : MemoryEditActionExtensions.TryParse(value, out var action)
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
        // Nominations only: the authority class (stored at Dream time; the curator replaces it with the class of the
        // evidence that still exists, MemoryEditQueue.LoadEvidenceAsync), and the change review it waits for.
        internal string? Authority { get; init; }
        internal bool ChangeStage { get; init; }
        internal IReadOnlyList<string> ConflictPaths { get; init; } = [];
        // Model-facing evidence (no ids or hashes), set by the curator from the live provenance.
        internal IReadOnlyList<MemoryEvidence> Evidence { get; init; } = [];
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
