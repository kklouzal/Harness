using Npgsql;
using NpgsqlTypes;
using System.Text.Json;

internal sealed class MemoryWikiWakeSignal : CoalescingWakeSignal { }

internal sealed partial class MemoryEditQueue
{
    internal async Task<TimeSpan> NextWakeDelayAsync(TimeSpan maximum, CancellationToken token)
    {
        DateTime? earliest = null;
        foreach (var owner in await AccountDirectory.ActiveOwnersAsync(_connectionString, token))
            if (await NextDueAsync(owner, token) is { } due && (earliest is null || due < earliest)) earliest = due;
        if (earliest is not { } at) return maximum;
        var wait = at.ToUniversalTime() - DateTime.UtcNow;
        // Avoid a hot loop for lock-contended ready heads; explicit enqueue wakes
        // bypass this small reconciliation floor.
        return wait < TimeSpan.FromMilliseconds(250) ? TimeSpan.FromMilliseconds(250)
            : wait > maximum ? maximum : wait;
    }

    private async Task<DateTime?> NextDueAsync(Guid owner, CancellationToken token)
    {
        // Use the same head priority as ClaimBatchAsync. A ready later edit may
        // not shorten the wait past an earlier backoff or live lease.
        const string sql = """
            WITH heads AS (
                SELECT DISTINCT ON (owner_user_id,agent_id) owner_user_id,agent_id,
                       CASE WHEN status='processing' THEN locked_at + interval '30 minutes'
                            ELSE available_at END AS due
                FROM memory_write_candidates WHERE owner_user_id=@owner AND status IN ('pending','processing')
                ORDER BY owner_user_id,agent_id,(origin='explicit') DESC,
                         CASE WHEN origin='explicit' THEN created_at ELSE effective_at END,created_at,id
            ), eligible AS (
                SELECT GREATEST(head.due, COALESCE((SELECT max(active.locked_at) + interval '30 minutes'
                    FROM memory_write_candidates active WHERE active.owner_user_id=head.owner_user_id
                      AND active.agent_id=head.agent_id AND active.status='processing'),head.due)) AS due
                FROM heads head
            )
            SELECT min(due) FROM eligible;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) as DateTime?;
    }

    internal async Task<MemoryQueueStatus> GetQueueStatusAsync(Guid owner, Guid agent, CancellationToken token)
    {
        // Expose only the coarse category prefix of persisted errors: a bounded
        // diagnostic suffix may quote model output and is kept for the database.
        const string sql = $$"""
            WITH scoped AS (
                SELECT id,status,origin,created_at,effective_at,available_at,locked_at,curation_stage,
                       curation_outcome->>'status' AS outcome,
                       substring(last_error from '^([a-z][a-z_]{0,63})(?::|$)') AS error
                FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent
            ), head AS (
                SELECT status,available_at,locked_at,error FROM scoped WHERE status IN ('pending','processing')
                ORDER BY (origin='explicit') DESC,
                    CASE WHEN origin='explicit' THEN created_at ELSE effective_at END,created_at,id LIMIT 1
            ), failures AS (
                SELECT error,count(*) AS failed FROM scoped WHERE status='failed'
                GROUP BY error ORDER BY count(*) DESC,error NULLS LAST LIMIT 10
            )
            SELECT count(*) FILTER(WHERE status='pending' AND available_at<=statement_timestamp() AND origin='explicit'),
                   count(*) FILTER(WHERE status='pending' AND available_at<=statement_timestamp() AND origin='dream'),
                   count(*) FILTER(WHERE status='pending' AND available_at>statement_timestamp()),
                   count(*) FILTER(WHERE status='processing'), count(*) FILTER(WHERE status='failed'),
                   min(created_at) FILTER(WHERE status='pending' AND available_at<=statement_timestamp()),
                   min(available_at) FILTER(WHERE status='pending' AND available_at>statement_timestamp()),
                   CASE WHEN count(*) FILTER(WHERE status='processing')>0 THEN 'processing'
                        ELSE (SELECT CASE WHEN available_at>statement_timestamp() THEN 'ordered_head_backoff' ELSE 'ready' END FROM head) END,
                   count(*) FILTER(WHERE status='curated'),
                   count(*) FILTER(WHERE status='curated' AND outcome='applied'),
                   count(*) FILTER(WHERE status='curated' AND outcome='already_represented'),
                   count(*) FILTER(WHERE status='curated' AND outcome='not_retained'),
                   (SELECT error FROM head),
                   ARRAY(SELECT error FROM failures ORDER BY failed DESC,error NULLS LAST),
                   ARRAY(SELECT failed FROM failures ORDER BY failed DESC,error NULLS LAST),
                   (SELECT count(*) FROM ({{RequeueEligibleSql}}) eligible
                    WHERE eligible.origin='dream' OR eligible.duplicate_rank=1),
                   count(*) FILTER(WHERE status IN ('pending','processing') AND curation_stage='change'),
                   count(*) FILTER(WHERE status='curated' AND outcome='updated'),
                   count(*) FILTER(WHERE status='curated' AND outcome='removed')
            FROM scoped;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        var errors = reader.GetFieldValue<string?[]>(13);
        var counts = reader.GetFieldValue<long[]>(14);
        if (errors.Length != counts.Length)
            throw new InvalidOperationException("Memory curation failure summary was inconsistent.");
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
            reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetDateTime(5), reader.IsDBNull(6) ? null : reader.GetDateTime(6),
            reader.IsDBNull(7) ? "idle" : reader.GetString(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10), reader.GetInt64(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            errors.Select((error, index) => new FailedCategoryCount(error, counts[index])).ToArray(), reader.GetInt64(15),
            reader.GetInt64(16), reader.GetInt64(17), reader.GetInt64(18));
    }

    internal async Task<bool> AgentExistsAsync(Guid owner, Guid agent, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);", ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        return await command.ExecuteScalarAsync(token) is true;
    }

    internal const int MaxListedExplicitRequests = 30;
    internal const int ExplicitRequestSnippetLength = 240;

    // What became of an explicit request: its curation outcome and the pages it changed or
    // already matched. The curator's free-text reason and error diagnostics stay private.
    internal sealed record ExplicitRequest(Guid Id, string Action, string Snippet, bool Truncated, string Status,
        string? Outcome, IReadOnlyList<string> PagePaths, string? Error, DateTime CreatedAt, DateTime UpdatedAt);

    // The agent's newest explicit requests (memory_edit calls and Wiki-view requests), newest
    // first; null when the agent is not the owner's.
    internal async Task<IReadOnlyList<ExplicitRequest>?> ListExplicitRequestsAsync(Guid owner, Guid agent, CancellationToken token)
    {
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);
            SELECT id, action, left(content, @snippet), char_length(content) > @snippet, status,
                   curation_outcome->>'status',
                   COALESCE(ARRAY(SELECT jsonb_array_elements_text(
                       CASE WHEN jsonb_typeof(curation_outcome->'pagePaths')='array'
                            THEN curation_outcome->'pagePaths' ELSE '[]'::jsonb END) LIMIT 8), ARRAY[]::text[]),
                   substring(last_error from '^([a-z][a-z_]{0,63})(?::|$)'), created_at, updated_at
            FROM memory_write_candidates
            WHERE owner_user_id=@owner AND agent_id=@agent AND origin='explicit'
            ORDER BY created_at DESC, id DESC LIMIT @limit;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("snippet", ExplicitRequestSnippetLength);
        command.Parameters.AddWithValue("limit", MaxListedExplicitRequests);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        if (!reader.GetBoolean(0)) return null;
        await reader.NextResultAsync(token);
        var requests = new List<ExplicitRequest>();
        while (await reader.ReadAsync(token))
            requests.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3),
                reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetFieldValue<string[]>(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetDateTime(8), reader.GetDateTime(9)));
        return requests;
    }

    internal sealed record MemoryQueueStatus(long ReadyExplicit, long ReadyDream, long Delayed,
        long Processing, long Failed, DateTime? OldestReadyAt, DateTime? NextRetryAt, string State,
        long Completed, long Applied, long AlreadyRepresented, long NotRetained,
        string? HeadLastError, IReadOnlyList<FailedCategoryCount> FailedErrors,
        // Of Failed, those an explicit requeue would schedule; the rest were superseded and need nothing.
        long RequeueableFailed,
        // Dream nominations waiting for (or in) their change review; curated outcomes that changed or withdrew knowledge.
        long ChangeReviewWaiting = 0, long Updated = 0, long Removed = 0);

    internal const int MaxListedWikiChanges = 30;

    // A Dream nomination whose change review updated or removed Wiki knowledge (Memory status, Recent Wiki changes).
    internal sealed record WikiChange(Guid Id, string Snippet, bool Truncated, string? Authority, string Outcome,
        IReadOnlyList<string> PagePaths, DateTime EffectiveAt, DateTime CuratedAt);

    // The agent's newest Dream updated/removed outcomes, newest first; null when the agent is not the owner's.
    internal async Task<IReadOnlyList<WikiChange>?> ListWikiChangesAsync(Guid owner, Guid agent, CancellationToken token)
    {
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);
            SELECT id, left(content, @snippet), char_length(content) > @snippet, authority, curation_outcome->>'status',
                   COALESCE(ARRAY(SELECT jsonb_array_elements_text(
                       CASE WHEN jsonb_typeof(curation_outcome->'pagePaths')='array'
                            THEN curation_outcome->'pagePaths' ELSE '[]'::jsonb END) LIMIT 8), ARRAY[]::text[]),
                   effective_at, updated_at
            FROM memory_write_candidates
            WHERE owner_user_id=@owner AND agent_id=@agent AND origin='dream' AND status='curated'
              AND curation_outcome->>'status' IN ('updated','removed')
            ORDER BY updated_at DESC, id DESC LIMIT @limit;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("snippet", ExplicitRequestSnippetLength);
        command.Parameters.AddWithValue("limit", MaxListedWikiChanges);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        if (!reader.GetBoolean(0)) return null;
        await reader.NextResultAsync(token);
        var changes = new List<WikiChange>();
        while (await reader.ReadAsync(token))
            changes.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4), reader.GetFieldValue<string[]>(5), reader.GetDateTime(6), reader.GetDateTime(7)));
        return changes;
    }

    // Null means a persisted error without a recognizable coarse category.
    internal sealed record FailedCategoryCount(string? Error, long Count);

    // The failed requests an explicit requeue may schedule (RequeueFailedAsync), also counted by the queue status:
    // not a remember whose recall a later revise/forget suppressed, not an explicit request whose identical
    // action/content is active again or was curated by a later request (requeuing it would re-apply stale intent, e.g.
    // forget again what was remembered since), and of identical explicit failures only the oldest (duplicate_rank 1).
    private const string RequeueEligibleSql = RequeueEligibleHead + "  AND failed.agent_id=@agent\n" + RequeueEligibleTail;
    // The same predicate across every agent of the owner: the failed explicit requests the attention summary reports
    // (AttentionPages) are exactly the ones a requeue in Memory status would schedule.
    internal const string OwnerRequeueEligibleSql = RequeueEligibleHead + RequeueEligibleTail;
    private const string RequeueEligibleHead = """
        SELECT failed.id, failed.origin, failed.created_at, failed.effective_at,
               failed.agent_id, failed.action, failed.content, failed.content_hash, failed.updated_at,
               row_number() OVER (PARTITION BY failed.agent_id, failed.origin, failed.action, failed.content_hash
                   ORDER BY failed.created_at, failed.id) AS duplicate_rank
        FROM memory_write_candidates failed
        WHERE failed.owner_user_id=@owner AND failed.status='failed'

        """;
    private const string RequeueEligibleTail = """
          AND NOT EXISTS (
              SELECT 1 FROM agent_memory_recall_suppressions suppression
              WHERE suppression.owner_user_id=failed.owner_user_id
                AND suppression.agent_id=failed.agent_id AND suppression.memory_id=failed.id)
          AND NOT (failed.origin='explicit' AND EXISTS (
              SELECT 1 FROM memory_write_candidates active
              WHERE active.owner_user_id=failed.owner_user_id AND active.agent_id=failed.agent_id
                AND active.origin='explicit' AND active.action=failed.action
                AND active.content_hash=failed.content_hash
                AND (active.status IN ('pending','processing')
                     OR active.status='curated' AND active.created_at > failed.created_at)))
        """;

    internal const int MaxCurationRequeueBatch = 100;
    internal enum CurationRequeueOutcome { Requeued, NotFound, Conflict }
    internal sealed record CurationRequeueResult(CurationRequeueOutcome Outcome, int Requeued, long RemainingFailed);

    // Explicit recovery of terminal curation failures. This schedules work and
    // never performs provider work inline. Each selected request regains a
    // fresh attempt budget, keeps its original order position and retains its
    // last_error until a later attempt replaces it. Superseded work stays
    // failed: a remember whose recall was suppressed by a later revise/forget,
    // and an explicit request whose identical action/content is already active
    // (only the oldest failed duplicate of an identical group is selected).
    internal async Task<CurationRequeueResult> RequeueFailedAsync(Guid owner, Guid agent, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var exists = new NpgsqlCommand(
            "SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner FOR KEY SHARE;", connection, transaction))
        {
            exists.Parameters.AddWithValue("owner", owner); exists.Parameters.AddWithValue("agent", agent);
            if (await exists.ExecuteScalarAsync(token) is null)
                return new(CurationRequeueOutcome.NotFound, 0, 0);
        }
        int requeued;
        try
        {
            await using var update = new NpgsqlCommand($"""
                WITH eligible AS (
                    {RequeueEligibleSql}
                ), selected AS (
                    SELECT candidate.id
                    FROM memory_write_candidates candidate JOIN eligible ON eligible.id=candidate.id
                    WHERE candidate.status='failed' AND (eligible.origin='dream' OR eligible.duplicate_rank=1)
                    ORDER BY (eligible.origin='explicit') DESC,
                             CASE WHEN eligible.origin='explicit' THEN eligible.created_at ELSE eligible.effective_at END,
                             eligible.created_at, eligible.id
                    LIMIT @limit
                    FOR UPDATE OF candidate
                )
                UPDATE memory_write_candidates candidate
                SET status='pending', attempts=0, unavailable_attempts=0,
                    available_at=clock_timestamp(), updated_at=clock_timestamp()
                FROM selected
                WHERE candidate.id=selected.id AND candidate.status='failed';
                """, connection, transaction);
            update.Parameters.AddWithValue("owner", owner); update.Parameters.AddWithValue("agent", agent);
            update.Parameters.AddWithValue("limit", MaxCurationRequeueBatch);
            requeued = await update.ExecuteNonQueryAsync(token);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // An identical explicit request became active concurrently. Nothing
            // was scheduled; the caller can re-read status and decide again.
            return new(CurationRequeueOutcome.Conflict, 0, 0);
        }
        long remaining;
        await using (var count = new NpgsqlCommand("""
            SELECT count(*) FROM memory_write_candidates
            WHERE owner_user_id=@owner AND agent_id=@agent AND status='failed';
            """, connection, transaction))
        {
            count.Parameters.AddWithValue("owner", owner); count.Parameters.AddWithValue("agent", agent);
            remaining = (long)(await count.ExecuteScalarAsync(token))!;
        }
        if (requeued == 0)
            return new(CurationRequeueOutcome.Conflict, 0, remaining);
        await transaction.CommitAsync(token);
        _wake?.Signal();
        return new(CurationRequeueOutcome.Requeued, requeued, remaining);
    }
}

internal static class MemoryWikiEnhancements
{
    internal const string SchemaSql = """
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS curation_outcome jsonb;
        DO $$ BEGIN
            ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_curation_outcome_object
                CHECK (curation_outcome IS NULL OR (jsonb_typeof(curation_outcome)='object'
                    AND octet_length(curation_outcome::text)<=8192));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        CREATE INDEX IF NOT EXISTS memory_curation_ordered_scope_idx ON memory_write_candidates
            (owner_user_id,agent_id,(origin='explicit') DESC,
             (CASE WHEN origin='explicit' THEN created_at ELSE effective_at END),created_at,id)
            WHERE status IN ('pending','processing');
        CREATE INDEX IF NOT EXISTS memory_wiki_scope_path_order_idx ON agent_memory_wiki_pages
            (owner_user_id,agent_id,path COLLATE "C",id);
        """;
}

internal sealed partial class MemoryWikiStore
{
    internal sealed record DirectoryEntry(Guid Id, string Path, string Title, DateTime UpdatedAt,
        long Revision, int Bytes, DateTime CreatedAt);
    internal sealed record DirectoryPage(IReadOnlyList<DirectoryEntry> Pages, bool HasMore, string? NextCursor);
    private sealed record DirectoryCursor(int Version, Guid Agent, string Query, string After);

    /// <summary>The page has every word of @words (<see cref="TypedWords"/>) in its path, title or text; any page without words.</summary>
    internal const string HasWordsSql = """
        NOT EXISTS (SELECT 1 FROM unnest(@words) word WHERE strpos(lower(path),lower(word))=0
            AND strpos(lower(title),lower(word))=0 AND strpos(lower(markdown),lower(word))=0)
        """;

    internal async Task<DirectoryPage> DirectoryAsync(Guid owner, Guid agent, string? query, string? cursor,
        int limit, CancellationToken token)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var after = DecodeCursor(cursor, agent, query ?? "");
        const string sql = $"""
            SELECT id,path,title,updated_at,revision,octet_length(markdown),created_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id=@owner AND agent_id=@agent AND {HasWordsSql}
              AND (@after::text IS NULL OR path COLLATE "C">@after COLLATE "C")
            ORDER BY path COLLATE "C" LIMIT @limit;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("words", TypedWords.Of(query)); command.Parameters.AddWithValue("limit", limit + 1);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Text, (object?)after ?? DBNull.Value);
        var result = new List<DirectoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) result.Add(ReadDirectory(reader));
        var more = result.Count > limit;
        if (more) result.RemoveAt(result.Count - 1);
        return new(result, more, more ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new DirectoryCursor(1, agent, query ?? "", result[^1].Path))) : null);
    }

    internal const int MaximumRelatedPages = 8;

    /// <summary>
    /// The pages nearest to a typed search by memory_search's own ranking of Wiki passages (<see cref="MemoryRecallSearch"/>): by
    /// meaning and by any of the words, by words alone without <paramref name="embedding"/>; the best passage first. Pages with
    /// every typed word are left out: the directory lists them. Nothing that recall was told to forget is among them.
    /// </summary>
    internal async Task<IReadOnlyList<DirectoryEntry>> RelatedPagesAsync(Guid owner, Guid agent, string query,
        MemoryStore.QueryEmbedding? embedding, CancellationToken token)
    {
        var (words, literal) = ActiveMemoryText.SearchWords(query);
        // Every passage that either list found: several of them may be of one page.
        var found = await Recall.SearchAsync(owner, agent, words, embedding, new(Transcripts: false, ExcludeConversation: null,
            ExplicitRemembers: false, WholePageFallback: true, literal, RecallWords.Parse(query).NamesQuery), int.MaxValue, token);
        var ids = found.Candidates.Select(candidate => candidate.SourceId).Distinct().ToArray();
        if (ids.Length == 0) return [];
        const string sql = $"""
            SELECT id,path,title,updated_at,revision,octet_length(markdown),created_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id=@owner AND agent_id=@agent AND id=ANY(@ids) AND NOT {HasWordsSql}
            ORDER BY array_position(@ids,id) LIMIT @limit;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("words", TypedWords.Of(query)); command.Parameters.AddWithValue("ids", ids);
        command.Parameters.AddWithValue("limit", MaximumRelatedPages);
        var result = new List<DirectoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) result.Add(ReadDirectory(reader));
        return result;
    }

    internal static string? DecodeCursor(string? cursor, Guid agent, string query)
    {
        if (cursor is null) return null;
        if (cursor.Length > 4096) throw new ArgumentException("Wiki cursor is invalid.");
        try
        {
            var parsed = JsonSerializer.Deserialize<DirectoryCursor>(Convert.FromBase64String(cursor));
            if (parsed is null || parsed.Version != 1 || parsed.Agent != agent || parsed.Query != query
                || !MemoryWikiValidation.TryNormalizePath(parsed.After, out var after, out _) || after != parsed.After)
                throw new ArgumentException("Wiki cursor does not belong to this agent/query. Restart pagination.");
            return parsed.After;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        { throw new ArgumentException("Wiki cursor is invalid. Restart pagination.", exception); }
    }

    // The agent's Wiki revision: every page insert, update and delete advances it (harness_advance_wiki_revision); 0 before
    // the first page.
    internal async Task<long> CurrentRevisionAsync(Guid owner, Guid agent, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand(
            "SELECT current_revision FROM agent_memory_wiki_state WHERE owner_user_id=@owner AND agent_id=@agent;",
            ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        return await command.ExecuteScalarAsync(token) is long revision ? revision : 0;
    }

    // The pages of first lead, in their order; the others follow by the query's words.
    internal async Task<IReadOnlyList<DirectoryEntry>> TopicDirectoryAsync(Guid owner, Guid agent, string query,
        IReadOnlyCollection<Guid> first, CancellationToken token)
    {
        // Metadata is cheap discovery, not authority to overwrite unseen bodies.
        const string sql = """
            WITH terms AS (SELECT DISTINCT term FROM regexp_split_to_table(lower(@query),'[^[:alnum:]]+') term
                WHERE char_length(term)>=2 ORDER BY term LIMIT 32)
            SELECT id,path,title,updated_at,revision,octet_length(markdown),created_at
            FROM agent_memory_wiki_pages page WHERE owner_user_id=@owner AND agent_id=@agent
            ORDER BY array_position(@first,id),(lower(path)=lower(@query) OR lower(title)=lower(@query)) DESC,
                (SELECT count(*) FROM terms WHERE strpos(lower(path||' '||title),term)>0) DESC,
                updated_at DESC,path COLLATE "C" LIMIT 60;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("first", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, first.ToArray());
        var result = new List<DirectoryEntry>(); var bytes = 2;
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var item = ReadDirectory(reader);
            var size = JsonSerializer.SerializeToUtf8Bytes(item, MemoryWikiEditorial.Json).Length + 1;
            if (bytes + size > 24 * 1024) break;
            result.Add(item); bytes += size;
        }
        return result;
    }

    private static DirectoryEntry ReadDirectory(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(1),
        reader.GetString(2), reader.GetDateTime(3), reader.GetInt64(4), reader.GetInt32(5), reader.GetDateTime(6));

    internal async Task ValidateProposalAsync(Guid owner, Guid agent,
        IReadOnlyList<MemoryEditQueue.CuratorPageOperation> operations, bool forgetting, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        var connection = ownerDb.Connection;
        // An occupied new path is a correctable model/context mistake. Keep this
        // discovery outside the commit path, whose existing race guards remain
        // authoritative if another writer creates the path after this check.
        var newPaths = operations.Where(operation => operation.Action == CuratorPageAction.Upsert
            && operation.ExistingPageId is null && operation.ExistingUpdatedAt is null)
            .Select(operation => operation.Path).ToArray();
        if (newPaths.Length > 0)
        {
            await using var occupied = new NpgsqlCommand("""
                SELECT id,path FROM agent_memory_wiki_pages
                WHERE owner_user_id=@owner AND agent_id=@agent AND path=ANY(@paths)
                ORDER BY path COLLATE "C" LIMIT 1;
                """, connection);
            occupied.Parameters.AddWithValue("owner", owner); occupied.Parameters.AddWithValue("agent", agent);
            occupied.Parameters.AddWithValue("paths", newPaths);
            await using var reader = await occupied.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
                throw new WikiEditorialException([new("wiki_page_context", reader.GetString(1),
                    $"This path already belongs to page {reader.GetGuid(0):D}. Load its complete body before updating it; do not invent another spelling of the same subject.", true)]);
        }
        await MemoryWikiEditorial.ValidateFinalAsync(connection, null, owner, agent, operations, forgetting, token);
    }

    internal sealed record Backlink(string Id, string Path, string Title);
    internal sealed record LinkInspection(IReadOnlyList<Backlink> Backlinks, bool Incomplete,
        IReadOnlyList<string> MissingTargets, IReadOnlyList<WikiLintIssue> Lint, DateTime UpdatedAt);
    internal async Task<LinkInspection?> InspectLinksAsync(Guid owner, Guid agent, Guid pageId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, token, System.Data.IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        WikiPage page;
        await using (var selected = new NpgsqlCommand("""
            SELECT id,path,title,markdown,created_at,updated_at,revision FROM agent_memory_wiki_pages
            WHERE owner_user_id=@owner AND agent_id=@agent AND id=@id;
            """, connection, transaction))
        {
            selected.Parameters.AddWithValue("owner", owner); selected.Parameters.AddWithValue("agent", agent);
            selected.Parameters.AddWithValue("id", pageId);
            await using var reader = await selected.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            page = ReadPage(reader);
        }
        var info = MemoryWikiEditorial.Inspect(page.Path, page.Markdown);
        var missing = new List<string>();
        if (info.Links.Length > 0)
        {
            await using var targets = new NpgsqlCommand("SELECT path FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent AND path=ANY(@paths);", connection, transaction);
            targets.Parameters.AddWithValue("owner", owner); targets.Parameters.AddWithValue("agent", agent); targets.Parameters.AddWithValue("paths", info.Links);
            var found = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await targets.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) found.Add(reader.GetString(0));
            missing.AddRange(info.Links.Where(path => !found.Contains(path)));
        }
        var inbound = new List<Backlink>();
        var incomplete = info.Issues.Any(issue => issue.Code == "wiki_link_bound");
        await using (var command = MemoryWikiEditorial.LinkScanCommand(connection, transaction, owner, agent, [page.Path]))
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                if (reader.IsDBNull(3) || inbound.Count == 25) { incomplete = true; break; }
                if (MemoryWikiEditorial.LinkTargets(reader.GetString(3)).Contains(page.Path))
                    inbound.Add(new(reader.GetGuid(0).ToString("D"), reader.GetString(1), reader.GetString(2)));
            }
        }
        await transaction.CommitAsync(token);
        return new(inbound, incomplete, missing, info.Issues, page.UpdatedAt);
    }
}

internal sealed partial class MemoryMaintenanceStore
{
    internal static IReadOnlyList<MemoryEditQueue.CuratorPageOperation> ConsolidationOperations(
        IReadOnlyList<MemoryWikiStore.WikiPage> pages, IReadOnlyList<Guid> deletes,
        IReadOnlyList<MemoryMaintenanceCoordinator.WikiConsolidationUpdate> updates) =>
        deletes.Select(id => pages.Single(page => page.Id == id)).Select(page => new MemoryEditQueue.CuratorPageOperation(
            CuratorPageAction.Delete, page.Path, null, null, page.Id, page.UpdatedAt))
        .Concat(updates.Select(update =>
        {
            var page = pages.Single(page => page.Id == update.PageId);
            return new MemoryEditQueue.CuratorPageOperation(CuratorPageAction.Upsert, page.Path, update.Title,
                update.Markdown, page.Id, page.UpdatedAt);
        })).ToArray();

    internal async Task ValidateConsolidationPlanAsync(MaintenanceRun run, IReadOnlyList<MemoryWikiStore.WikiPage> pages,
        MemoryMaintenanceCoordinator.WikiConsolidationPlan plan, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, token);
        var connection = ownerDb.Connection;
        await MemoryWikiEditorial.ValidateFinalAsync(connection, null, run.OwnerUserId, run.AgentId,
            ConsolidationOperations(pages, plan.Deletes, plan.Updates), false, token);
    }
}
