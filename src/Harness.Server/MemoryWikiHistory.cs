using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>What wrote a Wiki page version: recorded on its history row (docs/memory.md "Page history").</summary>
internal enum WikiWriteCause { Curation, ChangeReview, Consolidation, Restore, Wording }

/// <summary>
/// Schema 41: Wiki page history (docs/memory.md "Page history"). A trigger on <c>agent_memory_wiki_pages</c> records every
/// content write in the same transaction, so no writer can skip it: an insert as <c>created</c> (no body), an update of the
/// path, title or body as <c>updated</c> and a delete as <c>deleted</c>, each with the version it replaced. What wrote it comes
/// from the transaction-local setting <c>harness.wiki_write</c> (<see cref="SetWriteContextAsync"/>); a write that sets none
/// is <c>unrecorded</c>. A page deleted with its agent or account leaves no history: its agent's rows go by cascade.
/// Retention: <see cref="RetentionDays"/> days, <see cref="WithdrawnRetentionDays"/> after a withdrawal marked a version
/// (<see cref="MarkWithdrawnAsync"/>), and at most <see cref="MaxVersionsPerPage"/> rows per page (the trigger drops older).
/// </summary>
internal static class MemoryWikiHistory
{
    // A month covers the review cycle the owner works in (Memory status, Recent Wiki changes) with margin: a wrong nightly
    // change is normally noticed within days. 100 rows per page keep more than three writes a day for the whole month (the
    // curator and consolidation write a page a few times a day at most) and bound a runaway writer to 100 bodies of a page.
    internal const int RetentionDays = 30;
    // Owner decision 2026-11-15: a version still
    // holding withdrawn knowledge stays restorable for a week after the withdrawal, then goes.
    internal const int WithdrawnRetentionDays = 7;
    internal const int MaxVersionsPerPage = 100;
    internal const int MaxRequestIds = 100;
    internal const int MaxListLimit = 50;

    internal static readonly string SchemaSql = $$"""
        CREATE TABLE IF NOT EXISTS agent_memory_wiki_page_history (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            page_id uuid NOT NULL,
            change text NOT NULL CHECK (change IN ('created', 'updated', 'deleted')),
            path text NOT NULL,
            title text NOT NULL,
            markdown text,
            revision bigint CHECK (revision > 0),
            changed_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            cause text NOT NULL CHECK (cause IN ('curation', 'change_review', 'consolidation', 'restore', 'unrecorded')),
            request_ids uuid[] NOT NULL DEFAULT '{}' CHECK (cardinality(request_ids) <= {{MaxRequestIds}}),
            maintenance_run_id uuid,
            restored_from uuid,
            withdrawn_at timestamp with time zone,
            FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            CONSTRAINT agent_memory_wiki_page_history_version_check
                CHECK ((change = 'created') = (markdown IS NULL) AND (markdown IS NULL) = (revision IS NULL)),
            CONSTRAINT agent_memory_wiki_page_history_withdrawn_check CHECK (withdrawn_at IS NULL OR markdown IS NOT NULL)
        );
        CREATE INDEX IF NOT EXISTS agent_memory_wiki_page_history_scope_idx
            ON agent_memory_wiki_page_history (owner_user_id, agent_id, changed_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS agent_memory_wiki_page_history_page_idx
            ON agent_memory_wiki_page_history (owner_user_id, agent_id, page_id, changed_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS agent_memory_wiki_page_history_retention_idx
            ON agent_memory_wiki_page_history (owner_user_id, changed_at);
        CREATE INDEX IF NOT EXISTS agent_memory_wiki_page_history_withdrawn_idx
            ON agent_memory_wiki_page_history (owner_user_id, withdrawn_at) WHERE withdrawn_at IS NOT NULL;

        CREATE OR REPLACE FUNCTION harness_record_wiki_page_history() RETURNS trigger LANGUAGE plpgsql AS $function$
        DECLARE
            context jsonb := NULLIF(current_setting('harness.wiki_write', TRUE), '')::jsonb;
            version agent_memory_wiki_pages;
            scope_owner uuid; scope_agent uuid; scope_page uuid;
        BEGIN
            IF TG_OP = 'INSERT' THEN version := NEW; ELSE version := OLD; END IF;
            scope_owner := version.owner_user_id; scope_agent := version.agent_id; scope_page := version.id;
            -- A page deleted with its agent or account: that cascade removes the agent's history too.
            IF TG_OP = 'DELETE' AND (NOT EXISTS (SELECT 1 FROM users WHERE id = scope_owner)
                    OR NOT EXISTS (SELECT 1 FROM agents WHERE id = scope_agent AND owner_user_id = scope_owner)) THEN
                RETURN NULL;
            END IF;
            INSERT INTO agent_memory_wiki_page_history (owner_user_id, agent_id, page_id, change, path, title, markdown, revision,
                    cause, request_ids, maintenance_run_id, restored_from)
            VALUES (scope_owner, scope_agent, scope_page,
                CASE TG_OP WHEN 'INSERT' THEN 'created' WHEN 'UPDATE' THEN 'updated' ELSE 'deleted' END,
                version.path, version.title, CASE WHEN TG_OP = 'INSERT' THEN NULL ELSE version.markdown END,
                CASE WHEN TG_OP = 'INSERT' THEN NULL ELSE version.revision END,
                COALESCE(context->>'cause', 'unrecorded'),
                ARRAY(SELECT jsonb_array_elements_text(COALESCE(context->'requests', '[]'::jsonb))::uuid),
                (context->>'run')::uuid, (context->>'restoredFrom')::uuid);
            DELETE FROM agent_memory_wiki_page_history old_version
            WHERE old_version.owner_user_id = scope_owner AND old_version.agent_id = scope_agent AND old_version.page_id = scope_page
              AND (old_version.changed_at, old_version.id) < (
                  SELECT kept.changed_at, kept.id FROM agent_memory_wiki_page_history kept
                  WHERE kept.owner_user_id = scope_owner AND kept.agent_id = scope_agent AND kept.page_id = scope_page
                  ORDER BY kept.changed_at DESC, kept.id DESC OFFSET {{MaxVersionsPerPage - 1}} LIMIT 1);
            RETURN NULL;
        END $function$;
        DROP TRIGGER IF EXISTS agent_memory_wiki_pages_history_write ON agent_memory_wiki_pages;
        CREATE TRIGGER agent_memory_wiki_pages_history_write AFTER INSERT OR DELETE ON agent_memory_wiki_pages
            FOR EACH ROW EXECUTE FUNCTION harness_record_wiki_page_history();
        DROP TRIGGER IF EXISTS agent_memory_wiki_pages_history_update ON agent_memory_wiki_pages;
        CREATE TRIGGER agent_memory_wiki_pages_history_update AFTER UPDATE OF path, title, markdown ON agent_memory_wiki_pages
            FOR EACH ROW WHEN (OLD.path IS DISTINCT FROM NEW.path OR OLD.title IS DISTINCT FROM NEW.title
                OR OLD.markdown IS DISTINCT FROM NEW.markdown)
            EXECUTE FUNCTION harness_record_wiki_page_history();
        """;

    /// <summary>Schema 65: the cause of the one-time wording cleanup (<see cref="MemoryWikiWording.CleanStoredPagesAsync"/>).</summary>
    internal const string WordingCauseSql = """
        DO $wording_cause$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'agent_memory_wiki_page_history'::regclass
                    AND conname = 'agent_memory_wiki_page_history_cause_check' AND pg_get_constraintdef(oid) LIKE '%wording%') THEN
                ALTER TABLE agent_memory_wiki_page_history DROP CONSTRAINT IF EXISTS agent_memory_wiki_page_history_cause_check;
                ALTER TABLE agent_memory_wiki_page_history ADD CONSTRAINT agent_memory_wiki_page_history_cause_check
                    CHECK (cause IN ('curation', 'change_review', 'consolidation', 'restore', 'unrecorded', 'wording'));
            END IF;
        END $wording_cause$;
        """;

    internal static string CauseValue(WikiWriteCause cause) => cause switch
    {
        WikiWriteCause.Curation => "curation",
        WikiWriteCause.ChangeReview => "change_review",
        WikiWriteCause.Consolidation => "consolidation",
        WikiWriteCause.Restore => "restore",
        WikiWriteCause.Wording => "wording",
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };

    /// <summary>
    /// Names what the following page writes of this transaction are, for their history rows: the cause, the memory requests
    /// they apply, the maintenance run, or the history row a restore copies. Transaction-local; a later call replaces it.
    /// </summary>
    internal static async Task SetWriteContextAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, WikiWriteCause cause,
        CancellationToken cancellationToken, IReadOnlyCollection<Guid>? requestIds = null, Guid? maintenanceRunId = null,
        Guid? restoredFrom = null)
    {
        if (requestIds is { Count: > MaxRequestIds }) throw new ArgumentOutOfRangeException(nameof(requestIds));
        var context = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["cause"] = CauseValue(cause),
            ["requests"] = requestIds ?? [],
            ["run"] = maintenanceRunId,
            ["restoredFrom"] = restoredFrom,
        });
        await using var command = new NpgsqlCommand("SELECT set_config('harness.wiki_write', @context, TRUE);", connection, transaction);
        command.Parameters.AddWithValue("context", context);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The withdrawal contract (docs/memory.md "Page history"): call it in the transaction that applies a forget or a removal,
    /// after its page writes, with the pages that withdrawal updated or deleted. Every stored version of those pages written up
    /// to now (the one this withdrawal replaced included) may hold the withdrawn knowledge, so each is marked withdrawn now
    /// and is purged <see cref="WithdrawnRetentionDays"/> days later; an earlier mark is kept. A page created by the same
    /// write has no earlier version. Returns the versions newly marked.
    /// </summary>
    internal static async Task<int> MarkWithdrawnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid agentId, IReadOnlyCollection<Guid> pageIds, CancellationToken cancellationToken)
    {
        if (pageIds.Count == 0) return 0;
        await using var command = new NpgsqlCommand("""
            UPDATE agent_memory_wiki_page_history SET withdrawn_at = clock_timestamp()
            WHERE owner_user_id = @owner AND agent_id = @agent AND page_id = ANY(@pages)
              AND markdown IS NOT NULL AND withdrawn_at IS NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("pages", pageIds.Distinct().ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>One retention batch for one owner: versions past 30 days, and withdrawn versions past 7 days after the mark.</summary>
    internal const string PruneSql = """
        DELETE FROM agent_memory_wiki_page_history WHERE id IN (
            SELECT id FROM agent_memory_wiki_page_history
            WHERE owner_user_id = @owner AND (changed_at < @cutoff OR withdrawn_at < @withdrawn_cutoff)
            ORDER BY changed_at, id
            FOR UPDATE SKIP LOCKED
            LIMIT @limit);
        """;
}

internal sealed partial class MemoryWikiStore
{
    internal sealed record HistoryEntry(Guid Id, Guid PageId, string Change, string Path, string Title, long? Revision,
        DateTime ChangedAt, string Cause, IReadOnlyList<Guid> RequestIds, Guid? MaintenanceRunId, Guid? RestoredFrom,
        DateTime? WithdrawnAt, DateTime KeptUntil, int? Bytes);
    internal sealed record HistoryList(IReadOnlyList<HistoryEntry> Entries, string? NextCursor);
    /// <summary>
    /// One history row with the version it stored (<see cref="Markdown"/>, null for a creation) and the version that replaced
    /// it: <see cref="After"/> is "page" (the current page), "version" (a newer stored version), "deleted" (the change deleted
    /// the page) or "unavailable". <see cref="CurrentRevision"/> is the page's revision now, null when the page is absent: a
    /// restore sends it back as its expected revision.
    /// </summary>
    internal sealed record HistoryDetail(HistoryEntry Entry, string? Markdown, string After, string? AfterTitle, string? AfterMarkdown,
        long? CurrentRevision);
    private sealed record HistoryCursor(int Version, Guid Agent, Guid? Page, long Ticks, Guid Id);

    private const string EntryColumns = """
        id, page_id, change, path, title, revision, changed_at, cause, request_ids, maintenance_run_id, restored_from, withdrawn_at,
        LEAST(changed_at + make_interval(days => @retention_days),
            COALESCE(withdrawn_at + make_interval(days => @withdrawn_days), 'infinity')),
        octet_length(markdown)
        """;

    private static void AddRetention(NpgsqlCommand command)
    {
        command.Parameters.AddWithValue("retention_days", MemoryWikiHistory.RetentionDays);
        command.Parameters.AddWithValue("withdrawn_days", MemoryWikiHistory.WithdrawnRetentionDays);
    }

    private static HistoryEntry ReadEntry(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
        reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.GetDateTime(6),
        reader.GetString(7), reader.GetFieldValue<Guid[]>(8), reader.IsDBNull(9) ? null : reader.GetGuid(9),
        reader.IsDBNull(10) ? null : reader.GetGuid(10), reader.IsDBNull(11) ? null : reader.GetDateTime(11), reader.GetDateTime(12),
        reader.IsDBNull(13) ? null : reader.GetInt32(13));

    /// <summary>
    /// The agent's page versions, newest first, or one page's when <paramref name="pageId"/> is given (also a deleted page's).
    /// Null when the agent is not the owner's.
    /// </summary>
    internal async Task<HistoryList?> ListHistoryAsync(Guid owner, Guid agent, Guid? pageId, string? cursor, int limit,
        CancellationToken token)
    {
        if (limit is < 1 or > MemoryWikiHistory.MaxListLimit) throw new ArgumentOutOfRangeException(nameof(limit));
        var after = DecodeHistoryCursor(cursor, agent, pageId);
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        if (!await AgentExistsAsync(ownerDb.Connection, owner, agent, token)) return null;
        await using var command = new NpgsqlCommand($"""
            SELECT {EntryColumns}
            FROM agent_memory_wiki_page_history
            WHERE owner_user_id = @owner AND agent_id = @agent AND (@page::uuid IS NULL OR page_id = @page)
              AND (@after_at::timestamptz IS NULL OR (changed_at, id) < (@after_at, @after_id))
            ORDER BY changed_at DESC, id DESC
            LIMIT @limit;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        command.Parameters.Add("page", NpgsqlDbType.Uuid).Value = (object?)pageId ?? DBNull.Value;
        command.Parameters.Add("after_at", NpgsqlDbType.TimestampTz).Value = after is null ? DBNull.Value : new DateTime(after.Ticks, DateTimeKind.Utc);
        command.Parameters.Add("after_id", NpgsqlDbType.Uuid).Value = (object?)after?.Id ?? DBNull.Value;
        command.Parameters.AddWithValue("limit", limit + 1);
        AddRetention(command);
        var entries = new List<HistoryEntry>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) entries.Add(ReadEntry(reader));
        var more = entries.Count > limit;
        if (more) entries.RemoveAt(entries.Count - 1);
        return new(entries, more ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new HistoryCursor(1, agent, pageId, entries[^1].ChangedAt.ToUniversalTime().Ticks, entries[^1].Id))) : null);
    }

    private static HistoryCursor? DecodeHistoryCursor(string? cursor, Guid agent, Guid? page)
    {
        if (cursor is null) return null;
        if (cursor.Length > 1024) throw new ArgumentException("History cursor is invalid.");
        try
        {
            var parsed = JsonSerializer.Deserialize<HistoryCursor>(Convert.FromBase64String(cursor));
            if (parsed is null || parsed.Version != 1 || parsed.Agent != agent || parsed.Page != page
                || parsed.Ticks <= 0 || parsed.Ticks > DateTime.MaxValue.Ticks)
                throw new ArgumentException("History cursor does not belong to this list. Restart from the newest change.");
            return parsed;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        { throw new ArgumentException("History cursor is invalid. Restart from the newest change.", exception); }
    }

    private static async Task<bool> AgentExistsAsync(NpgsqlConnection connection, Guid owner, Guid agent, CancellationToken token,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM agents WHERE id = @agent AND owner_user_id = @owner;", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", agent);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    /// <summary>One history row, its stored version and the version after it (<see cref="HistoryDetail"/>); null when absent.</summary>
    internal async Task<HistoryDetail?> GetHistoryAsync(Guid owner, Guid agent, Guid historyId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, token, System.Data.IsolationLevel.RepeatableRead);
        var detail = await ReadDetailAsync(ownerDb.Connection, ownerDb.Transaction, owner, agent, historyId, token);
        await ownerDb.CommitAsync(token);
        return detail;
    }

    private static async Task<HistoryDetail?> ReadDetailAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid agent, Guid historyId, CancellationToken token)
    {
        HistoryEntry entry;
        string? markdown;
        await using (var command = new NpgsqlCommand($"""
            SELECT {EntryColumns}, markdown FROM agent_memory_wiki_page_history
            WHERE owner_user_id = @owner AND agent_id = @agent AND id = @id;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("id", historyId);
            AddRetention(command);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            entry = ReadEntry(reader);
            markdown = reader.IsDBNull(14) ? null : reader.GetString(14);
        }
        // Rows of a page leave oldest first (age, the per-page cap, a withdrawal marks every older version), so the next row of
        // this page, when there is one, is the version this change wrote; without one the current page is.
        (string Title, string? Markdown)? next = null;
        await using (var command = new NpgsqlCommand("""
            SELECT title, markdown FROM agent_memory_wiki_page_history
            WHERE owner_user_id = @owner AND agent_id = @agent AND page_id = @page AND (changed_at, id) > (@at, @id)
            ORDER BY changed_at, id LIMIT 1;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("page", entry.PageId);
            command.Parameters.AddWithValue("at", entry.ChangedAt);
            command.Parameters.AddWithValue("id", entry.Id);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token)) next = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }
        (string Title, string Markdown, long Revision)? current = null;
        await using (var command = new NpgsqlCommand("""
            SELECT title, markdown, revision FROM agent_memory_wiki_pages WHERE owner_user_id = @owner AND agent_id = @agent AND id = @page;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("page", entry.PageId);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token)) current = (reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
        }
        var (after, afterTitle, afterMarkdown) = entry.Change == "deleted" ? ("deleted", null, null)
            : next is { Markdown: not null } version ? ("version", version.Title, version.Markdown)
            : next is null && current is { } page ? ("page", page.Title, page.Markdown)
            : ("unavailable", (string?)null, (string?)null);
        return new(entry, markdown, after, afterTitle, afterMarkdown, current?.Revision);
    }

    internal enum RestoreOutcome { Restored, Unchanged, NotFound, NothingToRestore, Conflict, PathTaken, ConfirmationRequired }
    internal sealed record RestoreResult(RestoreOutcome Outcome, WikiPage? Page = null);

    /// <summary>
    /// Writes a stored version back as the page's newest revision (docs/memory.md "Restore"): the page's title and body, or
    /// the deleted page again under its id and path. <paramref name="expectedRevision"/> is the page's revision the owner saw
    /// (<see cref="HistoryDetail.CurrentRevision"/>), null for an absent page; any other state is a conflict. A version marked
    /// withdrawn needs <paramref name="confirmWithdrawn"/>. The write holds the agent's editorial lock like every Wiki writer,
    /// and its own history row names this one (cause <c>restore</c>). Recall suppressions are not touched.
    /// </summary>
    internal async Task<RestoreResult> RestoreHistoryAsync(Guid owner, Guid agent, Guid historyId, long? expectedRevision,
        bool confirmWithdrawn, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await AgentExistsAsync(connection, owner, agent, token, transaction)) return new(RestoreOutcome.NotFound);
        await MemoryWikiEditorial.AcquireAsync(connection, transaction, owner, agent, token);
        var detail = await ReadDetailAsync(connection, transaction, owner, agent, historyId, token);
        if (detail is null) return new(RestoreOutcome.NotFound);
        if (detail.Markdown is null) return new(RestoreOutcome.NothingToRestore);
        if (detail.CurrentRevision != expectedRevision) return new(RestoreOutcome.Conflict);
        if (detail.Entry.WithdrawnAt is not null && !confirmWithdrawn) return new(RestoreOutcome.ConfirmationRequired);
        var entry = detail.Entry;
        await MemoryWikiHistory.SetWriteContextAsync(connection, transaction, WikiWriteCause.Restore, token, restoredFrom: entry.Id);
        // A restore is the owner's act: blocks the page still holds keep their provenance, the others are the owner's now.
        var current = detail.CurrentRevision is null ? null
            : (await MemoryWikiProvenance.LoadAsync(connection, transaction, owner, agent, [entry.PageId], token)).GetValueOrDefault(entry.PageId);
        var provenance = MemoryWikiProvenance.Carry(current?.Pairs ?? [], detail.Markdown,
            new(MemoryWikiProvenance.Restore, null, MemoryWikiProvenance.OwnerSubject, null, DateTime.UtcNow));
        await using var write = new NpgsqlCommand(detail.CurrentRevision is null ? """
            INSERT INTO agent_memory_wiki_pages (id, owner_user_id, agent_id, path, title, markdown, block_provenance)
            VALUES (@page, @owner, @agent, @path, @title, @markdown, @provenance::jsonb)
            ON CONFLICT (owner_user_id, agent_id, path) DO NOTHING
            RETURNING id, path, title, markdown, created_at, updated_at, revision;
            """ : """
            UPDATE agent_memory_wiki_pages SET title = @title, markdown = @markdown, block_provenance = @provenance::jsonb,
                updated_at = GREATEST(clock_timestamp(), updated_at + interval '1 microsecond')
            WHERE owner_user_id = @owner AND agent_id = @agent AND id = @page AND revision = @expected
              AND (title, markdown) IS DISTINCT FROM (@title, @markdown)
            RETURNING id, path, title, markdown, created_at, updated_at, revision;
            """, connection, transaction);
        write.Parameters.AddWithValue("page", entry.PageId);
        write.Parameters.AddWithValue("owner", owner);
        write.Parameters.AddWithValue("agent", agent);
        write.Parameters.AddWithValue("path", entry.Path);
        write.Parameters.AddWithValue("title", entry.Title);
        write.Parameters.AddWithValue("markdown", detail.Markdown);
        write.Parameters.AddWithValue("provenance", MemoryWikiProvenance.Serialize(provenance));
        write.Parameters.Add("expected", NpgsqlDbType.Bigint).Value = (object?)expectedRevision ?? DBNull.Value;
        WikiPage? page = null;
        await using (var reader = await write.ExecuteReaderAsync(token))
            if (await reader.ReadAsync(token)) page = ReadPage(reader);
        // Every page writer holds the editorial lock, so the revision read under it cannot have moved: no row is an occupied
        // path for an absent page, and an identical title and body for a present one (nothing written, nothing recorded).
        if (page is null) return new(detail.CurrentRevision is null ? RestoreOutcome.PathTaken : RestoreOutcome.Unchanged);
        await transaction.CommitAsync(token);
        return new(RestoreOutcome.Restored, page);
    }
}

/// <summary>The owner's page history and Restore (docs/api.md "Memory Wiki history"). Every route is the agent owner's own.</summary>
internal static class MemoryWikiHistoryEndpoints
{
    internal const int DefaultLimit = 20;

    internal sealed record RestoreRequest(long? ExpectedRevision, bool ConfirmWithdrawn);

    internal static void MapMemoryWikiHistory(this WebApplication app)
    {
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/history", (Guid agentId, string? cursor, int? limit, MemoryWikiStore store,
            CurrentIdentity identity, CancellationToken token) => ListAsync(agentId, null, cursor, limit, store, identity, token));
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/pages/{pageId:guid}/history", (Guid agentId, Guid pageId, string? cursor,
            int? limit, MemoryWikiStore store, CurrentIdentity identity, CancellationToken token) =>
            ListAsync(agentId, pageId, cursor, limit, store, identity, token));
        app.MapGet("/api/agents/{agentId:guid}/memory-wiki/history/{historyId:guid}", GetAsync);
        app.MapPost("/api/agents/{agentId:guid}/memory-wiki/history/{historyId:guid}/restore", RestoreAsync);
    }

    private static async Task<IResult> ListAsync(Guid agentId, Guid? pageId, string? cursor, int? limit, MemoryWikiStore store,
        CurrentIdentity identity, CancellationToken token)
    {
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MemoryWikiHistory.MaxListLimit)
            return Results.BadRequest(new { error = $"Limit must be between 1 and {MemoryWikiHistory.MaxListLimit}." });
        try
        {
            var list = await store.ListHistoryAsync(identity.User.Id, agentId, pageId, cursor, size, token);
            return list is null ? Results.NotFound(new { error = "Memory wiki not found." })
                : Results.Ok(new
                {
                    entries = list.Entries,
                    nextCursor = list.NextCursor,
                    retentionDays = MemoryWikiHistory.RetentionDays,
                    withdrawnRetentionDays = MemoryWikiHistory.WithdrawnRetentionDays,
                });
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
    }

    private static async Task<IResult> GetAsync(Guid agentId, Guid historyId, MemoryWikiStore store, CurrentIdentity identity,
        CancellationToken token)
    {
        var detail = await store.GetHistoryAsync(identity.User.Id, agentId, historyId, token);
        return detail is null ? Results.NotFound(new { error = "This Wiki change is not in the history." }) : Results.Ok(detail);
    }

    private static async Task<IResult> RestoreAsync(Guid agentId, Guid historyId, RestoreRequest request, MemoryWikiStore store,
        MemoryStore memoryStore, CurrentIdentity identity, CancellationToken token)
    {
        var result = await store.RestoreHistoryAsync(identity.User.Id, agentId, historyId, request.ExpectedRevision,
            request.ConfirmWithdrawn, token);
        if (result.Outcome == MemoryWikiStore.RestoreOutcome.Restored) memoryStore.SignalIndex();
        return result.Outcome switch
        {
            MemoryWikiStore.RestoreOutcome.Restored => Results.Ok(new { restored = true, page = Summary(result.Page!) }),
            MemoryWikiStore.RestoreOutcome.Unchanged => Results.Ok(new { restored = false }),
            MemoryWikiStore.RestoreOutcome.NotFound => Results.NotFound(new { error = "This Wiki change is not in the history." }),
            MemoryWikiStore.RestoreOutcome.NothingToRestore => Results.BadRequest(new
            {
                error = "This change created the page, so there is no earlier version to restore.",
                code = "nothing_to_restore"
            }),
            MemoryWikiStore.RestoreOutcome.ConfirmationRequired => Results.Conflict(new
            {
                error = "This version holds knowledge that was asked to be forgotten. Confirm to restore it anyway.",
                code = "withdrawn_confirmation_required"
            }),
            MemoryWikiStore.RestoreOutcome.PathTaken => Results.Conflict(new
            {
                error = "Another page now uses this page's path. Rename or remove it first.",
                code = "path_taken"
            }),
            _ => Results.Conflict(new
            {
                error = "The page changed since you opened this version. Reload it and try again.",
                code = "revision_conflict"
            }),
        };
    }

    private static object Summary(MemoryWikiStore.WikiPage page) =>
        new { page.Id, page.Path, page.Title, page.Revision, page.UpdatedAt };
}
