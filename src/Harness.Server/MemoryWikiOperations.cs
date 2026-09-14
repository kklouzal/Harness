using Npgsql;
using NpgsqlTypes;
using System.Text.Json;

internal sealed class MemoryWikiWakeSignal : CoalescingWakeSignal { }

internal sealed partial class MemoryEditQueue
{
    internal async Task<TimeSpan> NextWakeDelayAsync(TimeSpan maximum, CancellationToken token)
    {
        // Use the same head priority as ClaimBatchAsync. A ready later edit may
        // not shorten the wait past an earlier backoff or live lease.
        const string sql = """
            WITH heads AS (
                SELECT DISTINCT ON (owner_user_id,agent_id) owner_user_id,agent_id,
                       CASE WHEN status='processing' THEN locked_at + interval '30 minutes'
                            ELSE available_at END AS due
                FROM memory_write_candidates WHERE status IN ('pending','processing')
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
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        var due = await command.ExecuteScalarAsync(token);
        if (due is not DateTime at) return maximum;
        var wait = at.ToUniversalTime() - DateTime.UtcNow;
        // Avoid a hot loop for lock-contended ready heads; explicit enqueue wakes
        // bypass this small reconciliation floor.
        return wait < TimeSpan.FromMilliseconds(250) ? TimeSpan.FromMilliseconds(250)
            : wait > maximum ? maximum : wait;
    }

    internal async Task<MemoryQueueStatus> GetQueueStatusAsync(Guid owner, Guid agent, CancellationToken token)
    {
        const string sql = """
            WITH scoped AS (
                SELECT id,status,origin,created_at,effective_at,available_at,locked_at,
                       curation_outcome->>'status' AS outcome
                FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent
            ), head AS (
                SELECT status,available_at,locked_at FROM scoped WHERE status IN ('pending','processing')
                ORDER BY (origin='explicit') DESC,
                    CASE WHEN origin='explicit' THEN created_at ELSE effective_at END,created_at,id LIMIT 1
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
                   count(*) FILTER(WHERE status='curated' AND outcome='not_retained')
            FROM scoped;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
            reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetDateTime(5), reader.IsDBNull(6) ? null : reader.GetDateTime(6),
            reader.IsDBNull(7) ? "idle" : reader.GetString(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10), reader.GetInt64(11));
    }

    internal sealed record MemoryQueueStatus(long ReadyExplicit, long ReadyDream, long Delayed,
        long Processing, long Failed, DateTime? OldestReadyAt, DateTime? NextRetryAt, string State,
        long Completed, long Applied, long AlreadyRepresented, long NotRetained);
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

    internal async Task<DirectoryPage> DirectoryAsync(Guid owner, Guid agent, string? query, string? cursor,
        int limit, CancellationToken token)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var after = DecodeCursor(cursor, agent, query ?? "");
        const string sql = """
            SELECT id,path,title,updated_at,revision,octet_length(markdown),created_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id=@owner AND agent_id=@agent
              AND (@query='' OR strpos(lower(path),lower(@query))>0 OR strpos(lower(title),lower(@query))>0
                   OR strpos(lower(markdown),lower(@query))>0)
              AND (@after::text IS NULL OR path COLLATE "C">@after COLLATE "C")
            ORDER BY path COLLATE "C" LIMIT @limit;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("query", query ?? ""); command.Parameters.AddWithValue("limit", limit + 1);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Text, (object?)after ?? DBNull.Value);
        var result = new List<DirectoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) result.Add(ReadDirectory(reader));
        var more = result.Count > limit;
        if (more) result.RemoveAt(result.Count - 1);
        return new(result, more, more ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new DirectoryCursor(1, agent, query ?? "", result[^1].Path))) : null);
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

    internal async Task<IReadOnlyList<DirectoryEntry>> TopicDirectoryAsync(Guid owner, Guid agent, string query,
        CancellationToken token)
    {
        // Metadata is cheap discovery, not authority to overwrite unseen bodies.
        const string sql = """
            WITH terms AS (SELECT DISTINCT term FROM regexp_split_to_table(lower(@query),'[^[:alnum:]]+') term
                WHERE char_length(term)>=2 ORDER BY term LIMIT 32)
            SELECT id,path,title,updated_at,revision,octet_length(markdown),created_at
            FROM agent_memory_wiki_pages page WHERE owner_user_id=@owner AND agent_id=@agent
            ORDER BY (lower(path)=lower(@query) OR lower(title)=lower(@query)) DESC,
                (SELECT count(*) FROM terms WHERE strpos(lower(path||' '||title),term)>0) DESC,
                updated_at DESC,path COLLATE "C" LIMIT 60;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        command.Parameters.AddWithValue("query", query);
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
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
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
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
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
        var info = MemoryWikiEditorial.Inspect(page.Path, page.Title, page.Markdown);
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
                var structure = MemoryWikiEditorial.Inspect(reader.GetString(1), reader.GetString(2), reader.GetString(3));
                incomplete |= structure.Issues.Any(issue => issue.Code == "wiki_link_bound");
                if (structure.Links.Contains(page.Path, StringComparer.Ordinal))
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
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await MemoryWikiEditorial.ValidateFinalAsync(connection, null, run.OwnerUserId, run.AgentId,
            ConsolidationOperations(pages, plan.Deletes, plan.Updates), false, token);
    }
}
