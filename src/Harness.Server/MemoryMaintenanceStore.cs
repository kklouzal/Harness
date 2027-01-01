using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

internal sealed partial class MemoryMaintenanceStore
{
    internal const int BaselineConsolidationProviderCalls = 6;
    internal const int MaxConsolidationProviderCallsPerDay = 24;
    internal const int ConsolidationCatchUpTargetDays = 7;
    internal const int MaxConsolidationDatabasePagesPerDay = 2_048;
    internal const int ConsolidationIndexBatchSize = 256;
    internal const int ConsolidationEmbeddingBatchSize = 32;
    internal const int MaxConsolidationEmbeddingInputUtf8Bytes = 512 * 1024;
    internal const int MaxConsolidationNeighbors = 8;
    internal const int MaxAttempts = 5;
    internal static readonly TimeSpan ConsolidationAssuranceInterval = TimeSpan.FromDays(30);
    internal static readonly TimeSpan ConsolidationOverdueInterval = TimeSpan.FromHours(6);
    // Dreaming runs at local midnight (owner design 2026-11-13). A finished turn is evidence for that night's run: full
    // pages are dreamed whatever the conversation is doing (a page is full when finished messages remain beyond it, so the
    // newest exchange is never on it), and the rest once the conversation has been idle this long at the cutoff, so a
    // rewind or a correction shortly after a turn usually lands first.
    internal static readonly TimeSpan DreamIdlePeriod = TimeSpan.FromHours(8);
    // Dream production waits while the agent has this many uncurated write candidates
    // (ClaimAsync); maintenance status reports the hold.
    internal const int DreamCandidateHoldLimit = 100;
    // Maintenance status lists at most this many conversations with Dream work.
    internal const int MaxStatusTranscripts = 50;
    // Model-facing role is not human authorship. These tables are Core-owned
    // admission provenance; the transcript content/hash itself stays unchanged.
    // A turn Harness started itself writes its opening user message (request id
    // wake:…, ConversationReadModels.WakeSql): a wake batch, or a scheduled job's
    // result notice (CronDelivery), which has no wake row of its own.
    internal const string DreamOriginSql = """
        CASE
            WHEN message.role='user' AND EXISTS (
                SELECT 1 FROM subagent_tasks child WHERE child.id=message.run_id
                  AND child.owner_user_id=message.owner_user_id
                  AND child.child_conversation_id=message.conversation_id) THEN 'delegated_instruction'
            WHEN message.role='user' AND EXISTS (
                SELECT 1 FROM conversation_wakes wake WHERE wake.delivered_run_id=message.run_id
                  AND wake.delivery_kind='turn') THEN 'internal_continuation'
            WHEN message.role='user' AND EXISTS (
                SELECT 1 FROM cron_job_runs scheduled WHERE scheduled.run_id=message.run_id) THEN 'scheduled_request'
            WHEN message.role='user' AND EXISTS (
                SELECT 1 FROM runs harness_turn WHERE harness_turn.id=message.run_id
                  AND harness_turn.owner_user_id=message.owner_user_id
                  AND harness_turn.request_id LIKE 'wake:%') THEN 'internal_continuation'
            WHEN message.role='user' THEN 'user_request'
            WHEN EXISTS (SELECT 1 FROM subagent_tasks child
                WHERE child.owner_user_id=message.owner_user_id
                  AND child.child_conversation_id=message.conversation_id) THEN 'delegated_assistant_report'
            ELSE 'assistant_report'
        END
        """;
    // A user turn ends when its run does; an assistant reply counts only from a
    // succeeded run. A run-less message is complete when written. No message is complete
    // before it exists, so a frozen run never admits one written after its cutoff. A branch's copy is its original's evidence.
    // 'infinity' selects every completed turn (backlog counts). An agent's heartbeat is never evidence.
    internal static string DreamMessageEligibleSql(string message, string run, string eligibleBefore) => $"""
        ({message}.created_at <= {eligibleBefore} AND {message}.copied_from_id IS NULL AND NOT {AgentHeartbeat.ConversationSql($"{message}.conversation_id")}
          AND ({message}.run_id IS NULL
            OR ({run}.completed_at <= {eligibleBefore} AND (
                ({message}.role='user' AND {run}.status IN ('succeeded','failed','cancelled'))
                OR ({message}.role='assistant' AND {run}.status='succeeded')))))
        """;
    private readonly string _connectionString;
    // Dreaming and consolidation follow local days of the instance's time zone in production (InstanceTimeZone: the
    // zone the status snapshot and commands use; docs/memory.md#dreaming), and of a test clock's own zone.
    private readonly TimeProvider _clock;
    private readonly TimeZoneInfo _zone;

    internal MemoryMaintenanceStore(IConfiguration configuration, TimeProvider clock)
        : this(configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException(
                "Required configuration 'ConnectionStrings:Postgres' is missing or empty."), clock)
    {
    }

    internal MemoryMaintenanceStore(string connectionString, TimeProvider clock)
    {
        _connectionString = connectionString;
        _clock = clock;
        _zone = ReferenceEquals(clock, TimeProvider.System) ? InstanceTimeZone.Current.Zone : clock.LocalTimeZone;
    }

    // The start of the next local day after the instant: when a daily cycle that
    // last ran (or failed) at that instant is next due.
    internal DateTime NextDayStart(DateTime instantUtc) => LocalDays.NextDayStart(instantUtc, _zone);

    // What the scheduler will do with one conversation's Dream evidence (maintenance status).
    internal MemoryDreamForecast.Forecast DreamForecast(DreamTranscriptStatus transcript) =>
        MemoryDreamForecast.For(transcript, _clock.GetUtcNow().UtcDateTime, _zone);

    // The next local midnight: when the next daily Dreaming and consolidation cycle starts.
    internal DateTime NextCycleAt => NextDayStart(_clock.GetUtcNow().UtcDateTime);

    internal string TimeZoneName => ServerTimeZoneName.Describe(_zone, _clock.GetUtcNow().UtcDateTime);

    private readonly OwnerRotation _claimRotation = new();
    private readonly OwnerRotation _scheduleRotation = new();

    // Schedule scans run once a minute at most. Only active owners get new runs: these start model work.
    // Every daily cycle is due at the start of a local day, so the first scan after local midnight
    // (or after downtime) starts it; one day start serves the whole scan.
    internal async Task EnsureDueRunsAsync(CancellationToken cancellationToken = default)
    {
        var dayStart = LocalDays.DayStart(_clock.GetUtcNow().UtcDateTime, _zone);
        foreach (var owner in _scheduleRotation.Order(
                     await AccountDirectory.ActiveOwnersAsync(_connectionString, cancellationToken)))
        {
            _scheduleRotation.Served(owner);
            await EnsureDueRunsAsync(owner, dayStart, cancellationToken);
        }
    }

    private async Task EnsureDueRunsAsync(Guid ownerUserId, DateTime dayStart, CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO memory_maintenance_runs (
                id, owner_user_id, agent_id, conversation_id, kind, cutoff_at)
            -- The daily gates are cheap; the transcript checks below walk a conversation's messages.
            -- Materializing the gated set keeps the walk to conversations the gates admit.
            WITH gated AS MATERIALIZED (
                SELECT conversation.owner_user_id, conversation.agent_id, conversation.id
                FROM conversations conversation
                LEFT JOIN LATERAL (
                    SELECT
                      max(previous.cutoff_at) FILTER (
                        WHERE previous.status IN ('succeeded','failed')) AS last_assessment_at,
                      max(COALESCE(previous.completed_at, previous.cutoff_at)) FILTER (
                        WHERE previous.status='failed') AS last_failure_at
                    FROM memory_maintenance_runs previous
                    WHERE previous.owner_user_id=conversation.owner_user_id
                      AND previous.conversation_id=conversation.id
                      AND previous.kind='dream'
                ) schedule ON TRUE
                WHERE conversation.owner_user_id=@owner_user_id
                  AND NOT EXISTS (
                        SELECT 1 FROM memory_maintenance_runs active
                        WHERE active.owner_user_id=conversation.owner_user_id
                          AND active.conversation_id=conversation.id
                          AND active.kind='dream'
                          AND active.status IN ('pending','processing'))
                  -- A failure waits for the next local day.
                  AND COALESCE(schedule.last_failure_at, '-infinity'::timestamptz) < @day_start
                  -- One run per conversation per local day: its cutoff is the day's start, and it
                  -- drains everything due then. A page's stages run back to back within the run.
                  AND COALESCE(schedule.last_assessment_at, '-infinity'::timestamptz) < @day_start
            )
            SELECT gen_random_uuid(), conversation.owner_user_id, conversation.agent_id,
                   conversation.id, 'dream', @day_start
            FROM gated conversation
            -- Evidence is judged at the day start, never later that day, so evidence that
            -- becomes due during the day waits for the next local midnight.
            WHERE EXISTS (
                    SELECT 1 FROM memory_dream_pages page
                    WHERE page.owner_user_id=conversation.owner_user_id
                      AND page.conversation_id=conversation.id
                      AND page.completed_at IS NULL
                      AND page.available_at <= @day_start)
               -- A visible, eligible message that is on no page and has no memory-review receipt.
               OR EXISTS (
                    SELECT 1 FROM messages message
                    LEFT JOIN runs source_run ON source_run.id=message.run_id
                    WHERE message.owner_user_id=conversation.owner_user_id
                      AND message.conversation_id=conversation.id
                      AND {TranscriptVisibility.MessageSql("message")}
                      AND NOT EXISTS (
                          SELECT 1 FROM memory_dream_page_messages item
                          WHERE item.source_message_id=message.id)
                      AND message.role IN ('user','assistant')
                      AND {DreamMessageEligibleSql("message", "source_run", "@day_start")}
                      AND NOT EXISTS (
                          SELECT 1 FROM memory_dream_receipts receipt
                          WHERE receipt.source_message_id=message.id AND receipt.stage=1))
            ON CONFLICT (owner_user_id, conversation_id)
                WHERE kind='dream' AND conversation_id IS NOT NULL
                  AND status IN ('pending','processing')
            DO NOTHING;

            INSERT INTO agent_memory_wiki_state (owner_user_id, agent_id)
            SELECT owner_user_id, id FROM agents WHERE owner_user_id=@owner_user_id
            ON CONFLICT (owner_user_id, agent_id) DO NOTHING;

            INSERT INTO memory_maintenance_runs (
                id, owner_user_id, agent_id, kind, cutoff_at, target_revision,
                target_page_count, provider_call_limit)
            SELECT gen_random_uuid(), agent.owner_user_id, agent.id, 'consolidate',
                   CASE WHEN continuation.incomplete
                        THEN continuation.cutoff_at ELSE clock_timestamp() END,
                   CASE WHEN continuation.incomplete
                        THEN continuation.target_revision ELSE wiki.current_revision END,
                   CASE WHEN continuation.incomplete
                        THEN continuation.target_page_count ELSE page_count.value END,
                   GREATEST(@baseline_calls, LEAST(@maximum_calls,
                       CEIL((CASE WHEN continuation.incomplete
                                  THEN continuation.target_page_count
                                  ELSE page_count.value END)::numeric
                           / @catch_up_days)::integer))
            FROM agents agent
            JOIN agent_memory_wiki_state wiki
              ON wiki.owner_user_id=agent.owner_user_id AND wiki.agent_id=agent.id
            CROSS JOIN LATERAL (
                SELECT count(*)::integer AS value
                FROM agent_memory_wiki_pages page
                WHERE page.owner_user_id=agent.owner_user_id
                  AND page.agent_id=agent.id
            ) page_count
            LEFT JOIN LATERAL (
                SELECT NOT previous.consolidation_complete AS incomplete,
                       previous.cutoff_at, previous.target_revision,
                       previous.target_page_count, previous.embedding_unavailable,
                       previous.failed_embedding_profile_fingerprint
                FROM memory_maintenance_runs previous
                WHERE previous.owner_user_id = agent.owner_user_id
                  AND previous.agent_id = agent.id
                  AND previous.kind = 'consolidate'
                ORDER BY previous.created_at DESC, previous.id DESC
                LIMIT 1
            ) continuation ON TRUE
            WHERE agent.owner_user_id = @owner_user_id
              AND NOT EXISTS (
                SELECT 1 FROM memory_maintenance_runs active
                WHERE active.owner_user_id = agent.owner_user_id
                  AND active.agent_id = agent.id
                  AND active.kind = 'consolidate'
                  AND active.status IN ('pending', 'processing'))
              AND (
                  -- One window per local day, opened at its start; a failure waits for the next.
                  (COALESCE((
                    SELECT max(previous.created_at)
                    FROM memory_maintenance_runs previous
                    WHERE previous.owner_user_id = agent.owner_user_id
                      AND previous.agent_id = agent.id
                      AND previous.kind = 'consolidate'), '-infinity'::timestamptz) < @day_start
                    AND COALESCE((
                      SELECT max(previous.completed_at)
                      FROM memory_maintenance_runs previous
                      WHERE previous.owner_user_id = agent.owner_user_id
                        AND previous.agent_id = agent.id
                        AND previous.kind = 'consolidate'
                        AND previous.status = 'failed'), '-infinity'::timestamptz) < @day_start)
              -- Vector dimensions alone do not establish compatibility: embeddings
              -- from distinct providers or models occupy distinct coordinate spaces.
              -- Re-open a bounded window immediately whenever the selected profile
              -- differs, so completed Wiki pages cannot retain stale vectors for a
              -- day while the ordinary-memory index is already rebuilding.
              OR EXISTS (
                  SELECT 1
                  FROM provider_defaults defaults
                  JOIN providers embedding_provider
                    ON embedding_provider.id = defaults.default_embedding_provider_id
                   AND embedding_provider.owner_user_id IS NULL
                   AND embedding_provider.enabled
                   AND embedding_provider.embedding_dimensions IS NOT NULL
                  JOIN agent_memory_wiki_pages page
                    ON page.owner_user_id = agent.owner_user_id
                   AND page.agent_id = agent.id
                  LEFT JOIN memory_consolidation_page_state indexed
                    ON indexed.page_id = page.id
                  WHERE defaults.owner_user_id IS NULL
                    -- A completed lexical fallback must not turn a NULL vector
                    -- into an immediate retry loop against the unchanged failed
                    -- profile. The normal daily gate still retries it. Fresh
                    -- revisions are eligible after the old frozen target settles;
                    -- incomplete targets retain their bounded catch-up lifecycle.
                    AND (NOT COALESCE(continuation.embedding_unavailable,FALSE)
                      OR continuation.failed_embedding_profile_fingerprint IS DISTINCT FROM
                          harness_embedding_attempt_fingerprint(embedding_provider.*)
                      OR (NOT continuation.incomplete AND page.revision > continuation.target_revision))
                    -- An incomplete window inherits its frozen target, which never
                    -- indexes a newer revision; counting one reopened the window
                    -- as soon as it closed, every few minutes, all day.
                    AND (NOT COALESCE(continuation.incomplete, FALSE)
                      OR page.revision <= continuation.target_revision)
                    AND (indexed.page_id IS NULL
                      OR indexed.indexed_revision <> page.revision
                      OR indexed.embedding IS NULL
                      OR indexed.embedding_revision <> page.revision
                      OR indexed.embedding_provider <> embedding_provider.id::text
                      OR indexed.embedding_model <> {ProviderUsage.ModelSql("embedding_provider", ProviderPurpose.Embedding)}
                      OR indexed.embedding_dimensions <> embedding_provider.embedding_dimensions
                      OR indexed.embedding_provider_fingerprint IS DISTINCT FROM harness_embedding_profile_fingerprint(embedding_provider.*))
              ))
            ON CONFLICT (owner_user_id, agent_id)
                WHERE kind='consolidate' AND status IN ('pending', 'processing')
            DO NOTHING;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("day_start", dayStart);
        command.Parameters.AddWithValue("baseline_calls", BaselineConsolidationProviderCalls);
        command.Parameters.AddWithValue("maximum_calls", MaxConsolidationProviderCallsPerDay);
        command.Parameters.AddWithValue("catch_up_days", ConsolidationCatchUpTargetDays);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal Task<MaintenanceRun?> ClaimAsync(CancellationToken cancellationToken = default) =>
        _claimRotation.ClaimFirstAsync(_connectionString, ClaimAsync, cancellationToken);

    private async Task<MaintenanceRun?> ClaimAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH candidate AS (
                SELECT queued.id
                FROM memory_maintenance_runs queued
                WHERE queued.owner_user_id = @owner_user_id
                  AND ((queued.status = 'pending'
                        AND queued.available_at <= clock_timestamp())
                    OR (queued.status = 'processing'
                        AND queued.locked_at < clock_timestamp() - interval '30 minutes'))
                  AND (queued.kind<>'dream' OR (
                      SELECT count(*) FROM memory_write_candidates pending
                      WHERE pending.owner_user_id=queued.owner_user_id AND pending.agent_id=queued.agent_id
                        AND pending.status IN ('pending','processing')) < @candidate_hold)
                  AND (queued.kind='dream' OR NOT EXISTS (
                      SELECT 1 FROM memory_write_candidates edit
                      WHERE edit.owner_user_id=queued.owner_user_id
                        AND edit.agent_id=queued.agent_id
                        AND edit.status IN ('pending', 'processing')))
                  AND ((queued.kind='dream' AND NOT EXISTS (
                        SELECT 1 FROM memory_maintenance_runs consolidation
                        WHERE consolidation.owner_user_id=queued.owner_user_id
                          AND consolidation.agent_id=queued.agent_id
                          AND consolidation.kind='consolidate'
                          AND consolidation.status='processing'))
                    OR (queued.kind='consolidate'
                      AND NOT EXISTS (
                        SELECT 1 FROM memory_maintenance_runs dream
                        WHERE dream.owner_user_id=queued.owner_user_id
                          AND dream.agent_id=queued.agent_id
                          AND dream.kind='dream' AND dream.status='processing')
                      AND (queued.created_at
                              <= clock_timestamp() - @consolidation_overdue
                        OR NOT EXISTS (
                          SELECT 1 FROM memory_maintenance_runs dream
                          WHERE dream.owner_user_id=queued.owner_user_id
                            AND dream.agent_id=queued.agent_id
                            AND dream.kind='dream'
                            AND dream.status IN ('pending', 'processing')))))
                -- Due Dream runs go oldest first, not by available_at, which every quantum's release, load deferral
                -- or retry moves to now: ordering by it rotated through every pending conversation, interleaving their
                -- stages so each page left the provider's prefix cache before its next stage. Oldest first keeps one
                -- conversation's page chunks and stages back to back (LoadDueDreamPageAsync keeps the page) with its
                -- byte-identical source warm; curation batches still alternate between quanta. Total work is unchanged.
                ORDER BY CASE
                             WHEN queued.kind='consolidate'
                               AND queued.created_at <= clock_timestamp() - @consolidation_overdue
                               THEN 0
                             WHEN queued.kind='dream' THEN 1
                             ELSE 2
                         END,
                         CASE WHEN queued.kind='dream' THEN queued.created_at ELSE queued.available_at END,
                         queued.available_at, queued.created_at,
                         queued.id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            ), lease AS (SELECT gen_random_uuid() AS id)
            UPDATE memory_maintenance_runs run
            SET status = 'processing', locked_at = clock_timestamp(), lease_id = lease.id,
                updated_at = clock_timestamp()
            FROM candidate, lease
            WHERE run.id = candidate.id
            RETURNING run.id, run.owner_user_id, run.agent_id, run.conversation_id,
                      run.kind,
                      run.cutoff_at, run.provider_calls,
                      run.processed_count, run.skipped_count, run.attempts, run.lease_id,
                      run.target_revision, run.target_page_count, run.provider_call_limit,
                      run.database_pages, run.candidate_count, run.ambiguous_count,
                      run.chunk_count, run.consolidation_complete,
                      run.embedding_unavailable;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("consolidation_overdue", ConsolidationOverdueInterval);
        command.Parameters.AddWithValue("candidate_hold", DreamCandidateHoldLimit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new MaintenanceRun(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3),
            reader.GetString(4) == "dream" ? MaintenanceKind.Dream : MaintenanceKind.Consolidate,
            reader.GetDateTime(5),
            reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8),
            reader.GetInt32(9), reader.GetGuid(10),
            reader.IsDBNull(11) ? null : reader.GetInt64(11), reader.GetInt32(12),
            reader.GetInt32(13), reader.GetInt32(14), reader.GetInt32(15),
            reader.GetInt32(16), reader.GetInt32(17), reader.GetBoolean(18),
            reader.GetBoolean(19));
    }

    internal async Task<DreamMessageBatch> LoadDreamMessageBatchAsync(
        MaintenanceRun run,
        int limit,
        DateTime? afterCreatedAt = null,
        Guid? afterId = null,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null)
            return new([], false);
        var sql = $"""
            SELECT message.id, message.conversation_id, message.role,
                   message.content, message.created_at, message.run_id, {DreamOriginSql}
            FROM messages message
            JOIN conversations conversation
              ON conversation.id = message.conversation_id
             AND conversation.owner_user_id = message.owner_user_id
            LEFT JOIN runs run
              ON run.id = message.run_id
             AND run.owner_user_id = message.owner_user_id
             AND run.conversation_id = message.conversation_id
            WHERE message.owner_user_id = @owner_user_id
              AND conversation.agent_id = @agent_id
              AND conversation.id = @conversation_id
              AND message.role IN ('user','assistant')
              AND {TranscriptVisibility.MessageSql("message")}
              AND {DreamMessageEligibleSql("message", "run", "@eligible_before")}
              AND (@after_created_at::timestamptz IS NULL
                   OR (message.created_at, message.id) > (@after_created_at, @after_id))
              AND NOT EXISTS (SELECT 1 FROM memory_dream_page_messages item
                              WHERE item.source_message_id=message.id)
              AND NOT EXISTS (
                       SELECT 1 FROM memory_dream_receipts receipt
                       WHERE receipt.source_message_id=message.id AND receipt.stage=1)
            ORDER BY message.created_at, message.id
            LIMIT @fetch_limit;
            """;
        var messages = new List<DreamMessage>();
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("conversation_id", run.ConversationId.Value);
        command.Parameters.AddWithValue("eligible_before", run.CutoffAt);
        command.Parameters.AddWithValue("after_created_at", NpgsqlDbType.TimestampTz,
            (object?)afterCreatedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("after_id", NpgsqlDbType.Uuid,
            (object?)afterId ?? DBNull.Value);
        command.Parameters.AddWithValue("fetch_limit", limit + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (messages.Count <= limit && await reader.ReadAsync(cancellationToken))
            messages.Add(new DreamMessage(reader.GetGuid(0), reader.GetGuid(1),
                reader.GetString(2), reader.GetString(3), reader.GetDateTime(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5))
            { Origin = reader.GetString(6) });
        var hasMore = messages.Count > limit;
        if (hasMore) messages.RemoveAt(messages.Count - 1);
        await reader.DisposeAsync();
        if (messages.Count == 0) return new(messages, hasMore);

        return new(await ProjectDreamAttachmentsAsync(connection, messages, cancellationToken), hasMore);
    }

    internal async Task<DreamPage?> LoadDueDreamPageAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null) return null;
        const string pageSql = """
            SELECT id, current_stage, stage_item_cursor, stage_character_offset,
                   stage_one_completed_at, available_at, stage_chunk_tokens
            FROM memory_dream_pages
            WHERE owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND conversation_id=@conversation_id
              AND completed_at IS NULL
              AND available_at <= @cutoff_at
            ORDER BY available_at, created_at, id
            LIMIT 1;
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(pageSql, connection);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("conversation_id", run.ConversationId.Value);
        command.Parameters.AddWithValue("cutoff_at", run.CutoffAt);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var page = new DreamPage(
            reader.GetGuid(0), run.ConversationId.Value, reader.GetInt16(1),
            reader.GetInt32(2), reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetDateTime(4),
            reader.GetDateTime(5), [], reader.IsDBNull(6) ? null : reader.GetInt32(6));
        await reader.DisposeAsync();
        var (messages, anyHidden) = await LoadPageMessagesAsync(connection, page.Id, cancellationToken);
        if (anyHidden)
        {
            // A rewind hid a member after the page was frozen. Hidden content never reaches the
            // dreaming model, so the unfinished page is invalidated whole, as a projection change
            // is: its uncurated candidates are discarded (trigger) and its still-visible members
            // become eligible for a new page. Completed pages and curated results stay.
            var transaction = ownerDb.Transaction;
            if (await LockLeaseAsync(connection, transaction, run, cancellationToken))
            {
                // A page in the skill stage has finished its memory review; it is not paged again, it just ends.
                await using var retract = new NpgsqlCommand($"""
                    DELETE FROM memory_dream_pages current
                    WHERE current.id=@page_id AND current.stage_one_completed_at IS NULL
                      AND {HiddenPageMemberSql("current")};
                    {FinishSkillStageSql("current", "current.id=@page_id AND " + HiddenPageMemberSql("current"))}
                    """, connection, transaction);
                retract.Parameters.AddWithValue("page_id", page.Id);
                await retract.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            throw new DreamProjectionChangedException();
        }
        if (messages.Count == 0)
        {
            await using var exists = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM memory_dream_pages WHERE id=@page_id);",
                connection);
            exists.Parameters.AddWithValue("page_id", page.Id);
            if (await exists.ExecuteScalarAsync(cancellationToken) is true)
                throw new InvalidOperationException(
                    "A persisted Dreaming page had no transcript membership.");
            throw new DreamProjectionChangedException();
        }
        return page with { Messages = messages };
    }

    internal async Task<bool> CreateDreamPageAsync(
        MaintenanceRun run,
        IReadOnlyList<DreamMessage> messages,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null
            || messages.Count == 0
            || messages.Any(message => message.ConversationId != run.ConversationId)) return false;
        var pageId = Guid.NewGuid();
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        if (!await ValidateDreamPageMessagesAsync(
                connection, transaction, run, messages, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new DreamProjectionChangedException();
        }
        await using (var page = new NpgsqlCommand("""
            INSERT INTO memory_dream_pages (
                id, owner_user_id, agent_id, conversation_id, current_stage, available_at)
            VALUES (@page, @owner, @agent, @conversation, 1, @run_cutoff);
            """, connection, transaction))
        {
            page.Parameters.AddWithValue("page", pageId);
            page.Parameters.AddWithValue("owner", run.OwnerUserId);
            page.Parameters.AddWithValue("agent", run.AgentId);
            page.Parameters.AddWithValue("conversation", run.ConversationId.Value);
            page.Parameters.AddWithValue("run_cutoff", run.CutoffAt);
            await page.ExecuteNonQueryAsync(cancellationToken);
        }
        // One statement for the whole membership (up to MaxDreamPageMessages rows), not one round trip
        // per member while the lease and the parents' key shares are held.
        await using (var items = new NpgsqlCommand("""
            INSERT INTO memory_dream_page_messages (page_id, ordinal, source_message_id)
            SELECT @page, member.ordinal - 1, member.message_id
            FROM unnest(@messages) WITH ORDINALITY AS member(message_id, ordinal)
            ORDER BY member.ordinal;
            """, connection, transaction))
        {
            items.Parameters.AddWithValue("page", pageId);
            items.Parameters.AddWithValue("messages", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
                messages.Select(message => message.Id).ToArray());
            if (await items.ExecuteNonQueryAsync(cancellationToken) != messages.Count)
                throw new InvalidOperationException("A Dreaming page did not record its whole membership.");
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<MaintenanceRun?> RegisterProviderCallAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE memory_maintenance_runs
            SET provider_calls = provider_calls + 1, locked_at = clock_timestamp(),
                updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id
              AND (kind='dream' OR provider_calls < provider_call_limit)
            RETURNING provider_calls;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        AddScopeParameters(command, run);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is int providerCalls ? run with { ProviderCalls = providerCalls } : null;
    }

    internal async Task<bool> IsDreamPageCurrentAsync(
        MaintenanceRun run,
        DreamPage page,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null
            || page.ConversationId != run.ConversationId) return false;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM memory_dream_pages current
                WHERE current.id=@page_id
                  AND current.owner_user_id=@owner_user_id
                  AND current.agent_id=@agent_id
                  AND current.conversation_id=@conversation_id
                  AND current.current_stage=@stage
                  AND current.stage_item_cursor=@item_cursor
                  AND current.stage_character_offset=@character_offset
                  AND (SELECT count(*) FROM memory_dream_page_messages item
                       WHERE item.page_id=current.id)=@message_count
                  AND NOT {HiddenPageMemberSql("current")});
            """, connection);
        command.Parameters.AddWithValue("page_id", page.Id);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("conversation_id", run.ConversationId.Value);
        command.Parameters.AddWithValue("stage", page.Stage);
        command.Parameters.AddWithValue("item_cursor", page.StageItemCursor);
        command.Parameters.AddWithValue("character_offset", page.StageCharacterOffset);
        command.Parameters.AddWithValue("message_count", page.Messages.Count);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    internal async Task<bool> ResetFailureStreakAfterBenignDreamRaceAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Dream) return false;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE memory_maintenance_runs
            SET attempts=0, last_error=NULL, locked_at=clock_timestamp(),
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND kind='dream' AND status='processing' AND lease_id=@lease_id;
            """, connection);
        AddScopeParameters(command, run);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    internal Task<bool> RecordDreamProgressAsync(
        MaintenanceRun run,
        DreamPage page,
        IReadOnlyList<DreamMessage> suppliedMessages,
        IReadOnlyList<DreamNomination> edits,
        int nextItemCursor,
        int nextCharacterOffset,
        bool stageComplete,
        CancellationToken cancellationToken = default,
        bool continueToSkillStage = false,
        DreamSelfTuning.Attempt? attempt = null) =>
        RecordDreamChunkAsync(run, page, suppliedMessages, edits, nextItemCursor,
            nextCharacterOffset, stageComplete, unprocessable: false, continueToSkillStage, attempt, cancellationToken);

    // The single message at the cursor was reviewed, alone, and still drew no valid
    // decision. Its stage advances past it with an 'unprocessable' receipt, so the page
    // keeps moving without certifying the message as curated evidence. The skip
    // extends the run's failure streak; only a valid decision resets it.
    internal Task<bool> RecordUnprocessableDreamMessageAsync(
        MaintenanceRun run,
        DreamPage page,
        DreamMessage suppliedMessage,
        CancellationToken cancellationToken = default,
        bool continueToSkillStage = false,
        DreamSelfTuning.Attempt? attempt = null)
    {
        var nextItemCursor = page.StageItemCursor + 1;
        return RecordDreamChunkAsync(run, page, [suppliedMessage], [], nextItemCursor, 0,
            nextItemCursor == page.Messages.Count, unprocessable: true, continueToSkillStage, attempt, cancellationToken);
    }

    // Whether the conversation was idle for DreamIdlePeriod at the run's cutoff: no message and no run activity in that
    // period. Only then does the night's run page its partial tail (CreateNextDreamPageAsync takes full pages otherwise).
    internal async Task<bool> DreamConversationIdleAsync(MaintenanceRun run, CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null) return false;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT 1 FROM messages message
                    WHERE message.owner_user_id=@owner_user_id AND message.conversation_id=@conversation_id
                      AND message.created_at > @idle_since AND message.created_at <= @cutoff)
               AND NOT EXISTS (SELECT 1 FROM runs run
                    WHERE run.owner_user_id=@owner_user_id AND run.conversation_id=@conversation_id
                      AND run.created_at <= @cutoff
                      AND (run.completed_at IS NULL OR run.completed_at > @idle_since));
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", run.ConversationId.Value);
        command.Parameters.AddWithValue("cutoff", run.CutoffAt);
        command.Parameters.AddWithValue("idle_since", run.CutoffAt - DreamIdlePeriod);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    // Holds a page's skill stage until the next night: skill learning has not yet decided the windows holding its
    // messages, so there is nothing to compare a flag against yet.
    internal async Task<bool> DeferDreamSkillStageAsync(
        MaintenanceRun run,
        DreamPage page,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null
            || page.ConversationId != run.ConversationId || page.Stage != DreamSkillStage.Stage) return false;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await using var defer = new NpgsqlCommand("""
            UPDATE memory_dream_pages SET available_at=@next_night, updated_at=clock_timestamp()
            WHERE id=@page_id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND current_stage=2 AND completed_at IS NULL;
            """, connection, transaction);
        defer.Parameters.AddWithValue("next_night", NextDayStart(run.CutoffAt));
        defer.Parameters.AddWithValue("page_id", page.Id);
        defer.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        defer.Parameters.AddWithValue("agent_id", run.AgentId);
        if (await defer.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // Ends a page's skill stage without reading it: the conversation no longer qualifies (skill learning turned off, the
    // binding stopped allowing it, or no passed-over window is left to flag).
    internal async Task<bool> FinishDreamSkillStageAsync(
        MaintenanceRun run,
        DreamPage page,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null
            || page.ConversationId != run.ConversationId || page.Stage != DreamSkillStage.Stage) return false;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await using var finish = new NpgsqlCommand(
            FinishSkillStageSql("current", "current.id=@page_id AND current.owner_user_id=@owner_user_id AND current.agent_id=@agent_id"),
            connection, transaction);
        finish.Parameters.AddWithValue("page_id", page.Id);
        finish.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        finish.Parameters.AddWithValue("agent_id", run.AgentId);
        if (await finish.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // Ends the open skill stage of the pages the condition selects (alias `page`), with no receipts: nothing was read.
    internal static string FinishSkillStageSql(string page, string condition) => $"""
        UPDATE memory_dream_pages {page}
        SET stage_two_completed_at=clock_timestamp(), completed_at=clock_timestamp(),
            stage_item_cursor=0, stage_character_offset=0, stage_chunk_tokens=NULL,
            stage_retry_stage=NULL, stage_retry_until_item=NULL, updated_at=clock_timestamp()
        WHERE {page}.current_stage=2 AND {page}.completed_at IS NULL AND {condition};
        """;

    // A rejected range narrows later chunks of its stage to a source-token budget (DreamSizing.NarrowedBudget: half the
    // rejected chunk's measured source tokens), held until the cursor has traversed the rejected range rather than
    // regrowing into the same input after the first valid subchunk. failedMessageCount is the rejected range's message
    // count (1 for a single message or a segment of one). The budget must shrink, so a retry is never as large as the
    // chunk it replaces.
    internal async Task<bool> NarrowDreamChunkAsync(
        MaintenanceRun run,
        DreamPage page,
        int failedMessageCount,
        int budgetTokens,
        string error,
        CancellationToken cancellationToken = default,
        DreamSelfTuning.Attempt? attempt = null)
    {
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null
            || page.ConversationId != run.ConversationId || failedMessageCount < 1 || budgetTokens < 1
            || page.StageItemCursor < 0 || page.StageItemCursor >= page.Messages.Count
            || failedMessageCount > page.Messages.Count - page.StageItemCursor) return false;
        if (budgetTokens >= (page.StageChunkTokens ?? int.MaxValue)) return false;
        // The range is bounded by the immutable page's message count above.
        var retryUntilItem = page.StageItemCursor + failedMessageCount;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await using (var narrow = new NpgsqlCommand($"""
            UPDATE memory_dream_pages current
            SET stage_chunk_tokens=@budget_tokens,
                stage_retry_stage=@stage::smallint,
                stage_retry_until_item=CASE
                    WHEN stage_retry_stage=current_stage AND stage_retry_until_item>stage_item_cursor
                        THEN greatest(stage_retry_until_item,@retry_until_item)
                    ELSE @retry_until_item END,
                updated_at=clock_timestamp()
            WHERE id=@page_id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND conversation_id=@conversation_id AND current_stage=@stage
              AND stage_item_cursor=@item_cursor
              AND stage_character_offset=@character_offset
              AND (SELECT count(*) FROM memory_dream_page_messages item
                   WHERE item.page_id=current.id)=@message_count
              AND NOT {HiddenPageMemberSql("current")};
            """, connection, transaction))
        {
            narrow.Parameters.AddWithValue("budget_tokens", budgetTokens);
            narrow.Parameters.AddWithValue("retry_until_item", retryUntilItem);
            narrow.Parameters.AddWithValue("message_count", page.Messages.Count);
            narrow.Parameters.AddWithValue("page_id", page.Id);
            narrow.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            narrow.Parameters.AddWithValue("agent_id", run.AgentId);
            narrow.Parameters.AddWithValue("conversation_id", run.ConversationId.Value);
            narrow.Parameters.AddWithValue("stage", page.Stage);
            narrow.Parameters.AddWithValue("item_cursor", page.StageItemCursor);
            narrow.Parameters.AddWithValue("character_offset", page.StageCharacterOffset);
            if (await narrow.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new DreamProjectionChangedException();
            }
        }
        await using (var record = new NpgsqlCommand("""
            UPDATE memory_maintenance_runs
            SET last_error=@error, locked_at=clock_timestamp(), updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND status='processing' AND lease_id=@lease_id;
            """, connection, transaction))
        {
            AddScopeParameters(record, run);
            record.Parameters.AddWithValue("error", TextBounds.BoundDiagnostic(error, 1_000));
            if (await record.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        if (attempt is not null)
            await RecordDreamAttemptAsync(connection, transaction, run, page, retryUntilItem, DreamSelfTuning.Narrowed,
                attempt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // One Dream chunk attempt (DreamSelfTuning), in the transition that settles it, with the retention bound.
    private static async Task RecordDreamAttemptAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, MaintenanceRun run, DreamPage page, int endItem,
        string outcome, DreamSelfTuning.Attempt attempt, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand(DreamSelfTuning.InsertSql, connection, transaction);
        insert.Parameters.AddWithValue("id", run.Id);
        insert.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        insert.Parameters.AddWithValue("agent_id", run.AgentId);
        insert.Parameters.AddWithValue("attempt_page_id", page.Id);
        insert.Parameters.AddWithValue("attempt_stage", (short)page.Stage);
        insert.Parameters.AddWithValue("attempt_item_cursor", page.StageItemCursor);
        insert.Parameters.AddWithValue("attempt_end_item", endItem);
        insert.Parameters.AddWithValue("attempt_provider_id", attempt.ProviderId);
        insert.Parameters.AddWithValue("attempt_model", attempt.Model);
        insert.Parameters.AddWithValue("attempt_limit_source", attempt.LimitSource);
        insert.Parameters.AddWithValue("attempt_source_tokens", attempt.SourceTokens);
        insert.Parameters.AddWithValue("attempt_prompt_tokens", attempt.PromptTokens);
        insert.Parameters.AddWithValue("attempt_outcome", outcome);
        insert.Parameters.AddWithValue("attempt_rejection", (object?)attempt.Rejection ?? DBNull.Value);
        insert.Parameters.AddWithValue("attempt_generations", (short)attempt.Generations);
        insert.Parameters.AddWithValue("attempt_window", DreamSelfTuning.Window);
        insert.Parameters.AddWithValue("attempt_row_cap", DreamSelfTuning.RowCap);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    // The start budget the owner's recorded attempts with this provider and model support for the page (DreamSelfTuning).
    internal async Task<DreamSelfTuning.StartBudget> DreamStartBudgetAsync(
        MaintenanceRun run, DreamPage page, Guid providerId, string model, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(DreamSelfTuning.EvidenceSql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("provider_id", providerId);
        command.Parameters.AddWithValue("model", model);
        command.Parameters.AddWithValue("window", DreamSelfTuning.Window);
        var attempts = new List<DreamSelfTuning.Evidence>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                attempts.Add(new(reader.GetGuid(0), reader.GetInt16(1), reader.GetInt32(2), reader.GetInt32(3),
                    reader.GetInt32(4), reader.GetString(5), TimeSpan.FromSeconds(reader.GetDouble(6))));
        return DreamSelfTuning.Evaluate(attempts, page.Id);
    }

    private async Task<bool> RecordDreamChunkAsync(
        MaintenanceRun run,
        DreamPage page,
        IReadOnlyList<DreamMessage> suppliedMessages,
        IReadOnlyList<DreamNomination> edits,
        int nextItemCursor,
        int nextCharacterOffset,
        bool stageComplete,
        bool unprocessable,
        bool continueToSkillStage,
        DreamSelfTuning.Attempt? attempt,
        CancellationToken cancellationToken)
    {
        if (unprocessable && (edits.Count != 0 || suppliedMessages.Count != 1
                || nextItemCursor != page.StageItemCursor + 1)) return false;
        // The skill stage writes no memory; only the memory review (stage 1) can continue into it.
        if ((page.Stage == DreamSkillStage.Stage && edits.Count != 0)
            || (continueToSkillStage && page.Stage != 1)) return false;
        if (run.Kind != MaintenanceKind.Dream || run.ConversationId is null
            || page.ConversationId != run.ConversationId || suppliedMessages.Count == 0
            || page.StageItemCursor >= page.Messages.Count
            || suppliedMessages.Count > page.Messages.Count - page.StageItemCursor
            || nextItemCursor < page.StageItemCursor
            || nextItemCursor > page.Messages.Count || nextCharacterOffset < 0
            || stageComplete != (nextItemCursor == page.Messages.Count
                && nextCharacterOffset == 0)) return false;
        var itemAdvance = nextItemCursor - page.StageItemCursor;
        if ((itemAdvance == 0 && (suppliedMessages.Count != 1
                || nextCharacterOffset <= page.StageCharacterOffset
                || nextCharacterOffset >= page.Messages[page.StageItemCursor].Content.Length))
            || (itemAdvance > 0 && (nextCharacterOffset != 0
                || suppliedMessages.Count != itemAdvance))
            || suppliedMessages.Where((message, index) =>
                    message.Id != page.Messages[page.StageItemCursor + index].Id)
                .Any()) return false;
        var evidence = suppliedMessages.GroupBy(message => message.Id)
            .ToDictionary(group => group.Key, group => group.First());
        if (edits.Any(edit => edit.EvidenceMessageIds.Count == 0
                || edit.EvidenceMessageIds.Any(id => !evidence.ContainsKey(id))))
            return false;

        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await using (var lockPage = new NpgsqlCommand($"""
            SELECT id
            FROM memory_dream_pages current
            WHERE id=@page_id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND conversation_id=@conversation_id AND current_stage=@stage
              AND stage_item_cursor=@old_item_cursor
              AND stage_character_offset=@old_character_offset
              AND NOT {HiddenPageMemberSql("current")}
            FOR UPDATE;
            """, connection, transaction))
        {
            lockPage.Parameters.AddWithValue("page_id", page.Id);
            lockPage.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            lockPage.Parameters.AddWithValue("agent_id", run.AgentId);
            lockPage.Parameters.AddWithValue("conversation_id", run.ConversationId.Value);
            lockPage.Parameters.AddWithValue("stage", page.Stage);
            lockPage.Parameters.AddWithValue("old_item_cursor", page.StageItemCursor);
            lockPage.Parameters.AddWithValue("old_character_offset", page.StageCharacterOffset);
            if (await lockPage.ExecuteScalarAsync(cancellationToken) is not Guid)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new DreamProjectionChangedException();
            }
        }

        foreach (var edit in edits)
        {
            var effectiveAt = edit.EvidenceMessageIds.Max(id => evidence[id].CreatedAt);
            await using var insert = new NpgsqlCommand("""
                INSERT INTO memory_write_candidates (
                    id, owner_user_id, agent_id, action, content, content_hash,
                    origin, effective_at, evidence_message_ids, dream_maintenance_run_id,
                    dream_page_id, evidence_provenance, authority)
                SELECT gen_random_uuid(), @owner_user_id, @agent_id, 'nominate', @content,
                    @content_hash, 'dream', @effective_at, @evidence_message_ids, @run_id,
                    @page_id, provenance.value, harness_memory_evidence_authority(provenance.value)
                FROM (SELECT harness_memory_evidence_provenance(@owner_user_id, @evidence_message_ids) AS value) provenance
                ON CONFLICT (
                    owner_user_id, agent_id, origin, action, content_hash, dream_page_id)
                    WHERE status IN ('pending', 'processing')
                      AND origin='dream' AND dream_page_id IS NOT NULL
                DO NOTHING;
                """, connection, transaction);
            insert.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            insert.Parameters.AddWithValue("agent_id", run.AgentId);
            insert.Parameters.AddWithValue("run_id", run.Id);
            insert.Parameters.AddWithValue("page_id", page.Id);
            insert.Parameters.AddWithValue("content", edit.Content);
            insert.Parameters.AddWithValue("content_hash", NpgsqlDbType.Bytea,
                SHA256.HashData(Encoding.UTF8.GetBytes(edit.Content)));
            insert.Parameters.AddWithValue("effective_at", effectiveAt);
            insert.Parameters.AddWithValue("evidence_message_ids", edit.EvidenceMessageIds.ToArray());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (unprocessable)
        {
            var source = page.Messages[page.StageItemCursor];
            await using var skip = new NpgsqlCommand("""
                INSERT INTO memory_dream_receipts (
                    source_message_id, owner_user_id, agent_id, maintenance_run_id,
                    outcome, content_hash, projection_version, stage, page_id)
                VALUES (@message_id, @owner_user_id, @agent_id, @run_id,
                        'unprocessable', @content_hash, @projection_version, @stage, @page_id)
                ON CONFLICT (source_message_id, stage) DO NOTHING;
                """, connection, transaction);
            skip.Parameters.AddWithValue("message_id", source.Id);
            skip.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            skip.Parameters.AddWithValue("agent_id", run.AgentId);
            skip.Parameters.AddWithValue("run_id", run.Id);
            skip.Parameters.AddWithValue("stage", page.Stage);
            skip.Parameters.AddWithValue("page_id", page.Id);
            skip.Parameters.AddWithValue("content_hash", NpgsqlDbType.Bytea,
                SHA256.HashData(Encoding.UTF8.GetBytes(source.Content)));
            skip.Parameters.AddWithValue(
                "projection_version", AttachmentIndexProjection.Version);
            if (await skip.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }
        var processed = 0;
        if (stageComplete)
        {
            var (inserted, unprocessableCount) = await InsertReceiptsAsync(
                connection, transaction, run, page, cancellationToken);
            if (inserted + unprocessableCount != page.Messages.Count)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
            processed = inserted;
        }
        await using (var updatePage = new NpgsqlCommand("""
            UPDATE memory_dream_pages
            SET current_stage=CASE
                    WHEN @stage_complete AND current_stage=1 AND @skill_stage THEN 2
                    ELSE current_stage END,
                stage_item_cursor=CASE WHEN @stage_complete THEN 0 ELSE @next_item_cursor END,
                stage_character_offset=CASE WHEN @stage_complete THEN 0 ELSE @next_character_offset END,
                -- Hold the narrowed budget until the cursor reaches/passes the rejected
                -- range's end; subchunks need not stop exactly at that boundary.
                -- After that it doubles with each valid chunk (admission never exceeds the
                -- size policy's limit, so a large budget is harmless); a retired poison
                -- message clears the range and restarts it at the smallest segment size.
                -- Stage-tagged metadata from older-image writes is ignored/cleared.
                stage_chunk_tokens=CASE
                    WHEN @stage_complete THEN NULL
                    WHEN @unprocessable THEN @restart_tokens
                    WHEN stage_retry_stage=current_stage AND stage_retry_until_item>@next_item_cursor
                        THEN stage_chunk_tokens
                    -- No narrowed budget stays none (LEAST would turn NULL into @most_tokens).
                    WHEN stage_chunk_tokens IS NULL THEN NULL
                    ELSE LEAST(stage_chunk_tokens::bigint * 2, @most_tokens)::integer END,
                stage_retry_stage=CASE
                    WHEN NOT @stage_complete AND NOT @unprocessable
                        AND stage_retry_stage=current_stage AND stage_retry_until_item>@next_item_cursor
                        THEN stage_retry_stage END,
                stage_retry_until_item=CASE
                    WHEN NOT @stage_complete AND NOT @unprocessable
                        AND stage_retry_stage=current_stage AND stage_retry_until_item>@next_item_cursor
                        THEN stage_retry_until_item END,
                stage_one_completed_at=CASE
                    WHEN @stage_complete AND current_stage=1 THEN clock_timestamp()
                    ELSE stage_one_completed_at END,
                stage_two_completed_at=CASE
                    WHEN @stage_complete AND current_stage=2 THEN clock_timestamp()
                    ELSE stage_two_completed_at END,
                -- A page ends after stage 1, or after stage 2 when its conversation took the skill stage.
                completed_at=CASE
                    WHEN @stage_complete AND ((current_stage=1 AND NOT @skill_stage) OR current_stage=2)
                        THEN clock_timestamp()
                    ELSE completed_at END,
                -- The next stage follows at once in the same run (available_at stays due by its cutoff).
                updated_at=clock_timestamp()
            WHERE id=@page_id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND conversation_id=@conversation_id AND current_stage=@stage
              AND stage_item_cursor=@old_item_cursor
              AND stage_character_offset=@old_character_offset;
            """, connection, transaction))
        {
            updatePage.Parameters.AddWithValue("stage_complete", stageComplete);
            updatePage.Parameters.AddWithValue("unprocessable", unprocessable);
            updatePage.Parameters.AddWithValue("restart_tokens", DreamSizing.MinSegmentTokens);
            updatePage.Parameters.AddWithValue("most_tokens", (long)int.MaxValue);
            updatePage.Parameters.AddWithValue("skill_stage", continueToSkillStage);
            updatePage.Parameters.AddWithValue("next_item_cursor", nextItemCursor);
            updatePage.Parameters.AddWithValue("next_character_offset", nextCharacterOffset);
            updatePage.Parameters.AddWithValue("page_id", page.Id);
            updatePage.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            updatePage.Parameters.AddWithValue("agent_id", run.AgentId);
            updatePage.Parameters.AddWithValue("conversation_id", run.ConversationId.Value);
            updatePage.Parameters.AddWithValue("stage", page.Stage);
            updatePage.Parameters.AddWithValue("old_item_cursor", page.StageItemCursor);
            updatePage.Parameters.AddWithValue("old_character_offset", page.StageCharacterOffset);
            if (await updatePage.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        await using (var updateRun = new NpgsqlCommand("""
            UPDATE memory_maintenance_runs
            SET processed_count=processed_count + @processed,
                skipped_count=skipped_count + CASE WHEN @unprocessable THEN 1 ELSE 0 END,
                attempts=CASE WHEN @unprocessable THEN attempts + 1 ELSE 0 END,
                last_error=CASE WHEN @unprocessable THEN 'dream_unprocessable' END,
                locked_at=clock_timestamp(), updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND status='processing' AND lease_id=@lease_id;
            """, connection, transaction))
        {
            AddScopeParameters(updateRun, run);
            updateRun.Parameters.AddWithValue("processed", processed);
            updateRun.Parameters.AddWithValue("unprocessable", unprocessable);
            if (await updateRun.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        if (attempt is not null)
            await RecordDreamAttemptAsync(connection, transaction, run, page, nextItemCursor,
                unprocessable ? DreamSelfTuning.Unprocessable : DreamSelfTuning.Accepted, attempt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<int> RefreshConsolidationIndexAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate || run.TargetRevision is null
            || run.DatabasePages >= MaxConsolidationDatabasePagesPerDay) return 0;
        var remaining = Math.Min(ConsolidationIndexBatchSize,
            MaxConsolidationDatabasePagesPerDay - run.DatabasePages);
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return 0;
        await using var command = new NpgsqlCommand("""
            WITH dirty AS (
                SELECT page.id, page.owner_user_id, page.agent_id, page.revision,
                       page.path, page.title, page.markdown
                FROM agent_memory_wiki_pages page
                LEFT JOIN memory_consolidation_page_state state ON state.page_id=page.id
                WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
                  AND page.revision <= @target_revision
                  AND (state.page_id IS NULL OR state.indexed_revision <> page.revision)
                -- Revisions are unique within an agent's Wiki: the unique index's own order.
                ORDER BY page.revision
                FOR SHARE OF page
                LIMIT @limit
            ), indexed AS (
                INSERT INTO memory_consolidation_page_state (
                    page_id, owner_user_id, agent_id, indexed_revision,
                    content_hash, normalized_hash, routing_text, search_vector)
                SELECT dirty.id, dirty.owner_user_id, dirty.agent_id, dirty.revision,
                       sha256(convert_to(dirty.path || chr(31) || dirty.title || chr(31)
                           || dirty.markdown, 'UTF8')),
                       sha256(convert_to(upper(btrim(dirty.title)) || chr(31)
                           || btrim(replace(replace(dirty.markdown, E'\r\n', E'\n'),
                                            E'\r', E'\n')), 'UTF8')),
                       left(dirty.path || E'\n' || dirty.title || E'\n' || dirty.markdown,
                            16000),
                       to_tsvector('simple', left(dirty.path || E'\n' || dirty.title
                           || E'\n' || dirty.markdown, 16000))
                FROM dirty
                ON CONFLICT (page_id) DO UPDATE
                SET indexed_revision=EXCLUDED.indexed_revision,
                    content_hash=EXCLUDED.content_hash,
                    normalized_hash=EXCLUDED.normalized_hash,
                    routing_text=EXCLUDED.routing_text,
                    search_vector=EXCLUDED.search_vector,
                    embedding=NULL, embedding_provider=NULL, embedding_model=NULL,
                    embedding_dimensions=NULL, embedding_revision=NULL, embedding_provider_fingerprint=NULL,
                    chunk_offset=0, chunk_keep_page_id=NULL,
                    chunk_keep_revision=NULL, chunk_snapshot_revision=NULL,
                    updated_at=clock_timestamp()
                RETURNING page_id
            )
            , deleted_chunks AS (
                DELETE FROM memory_consolidation_embedding_chunks
                WHERE page_id IN (SELECT page_id FROM indexed)
            ) SELECT count(*) FROM indexed;
            """, connection, transaction);
        AddScopeParameters(command, run);
        command.Parameters.AddWithValue("target_revision", run.TargetRevision.Value);
        command.Parameters.AddWithValue("limit", remaining);
        var indexed = Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (indexed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }
        if (!await AdvanceConsolidationUnitAsync(
                connection, transaction, run, processed: 0, databasePages: indexed,
                candidateCount: 0, ambiguousCount: 0, chunkCount: 0,
                cancellationToken)) return 0;
        await transaction.CommitAsync(cancellationToken);
        return indexed;
    }

    internal async Task<IReadOnlyList<ConsolidationEmbeddingPage>>
        LoadConsolidationEmbeddingBatchAsync(
            MaintenanceRun run,
            string providerIdentity,
            string model,
            int dimensions,
            byte[] providerFingerprint,
            CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate || run.TargetRevision is null
            || run.ProviderCalls >= run.ProviderCallLimit) return [];
        var batchLimit = Math.Min(ConsolidationEmbeddingBatchSize,
            Math.Max(1, MemoryTools.MaxProviderResponseBytes
                / Math.Max(1, dimensions * 24)));
        const string sql = """
            SELECT page.id, page.revision, state.routing_text
            FROM agent_memory_wiki_pages page
            JOIN memory_consolidation_page_state state ON state.page_id=page.id
            WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
              AND page.revision <= @target_revision
              AND state.indexed_revision=page.revision
              AND (state.embedding IS NULL
                OR state.embedding_revision <> page.revision
                OR state.embedding_provider <> @embedding_provider
                OR state.embedding_model <> @embedding_model
                OR state.embedding_dimensions <> @embedding_dimensions
                OR state.embedding_provider_fingerprint IS DISTINCT FROM @provider_fingerprint)
            ORDER BY (state.last_reviewed_revision < page.revision) DESC,
                     state.last_reviewed_at NULLS FIRST, page.revision, page.id
            LIMIT @limit;
            """;
        var pages = new List<ConsolidationEmbeddingPage>();
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("target_revision", run.TargetRevision.Value);
        command.Parameters.AddWithValue("embedding_provider", providerIdentity);
        command.Parameters.AddWithValue("embedding_model", model);
        command.Parameters.AddWithValue("embedding_dimensions", dimensions);
        command.Parameters.AddWithValue("provider_fingerprint", NpgsqlDbType.Bytea, providerFingerprint);
        command.Parameters.AddWithValue("limit", batchLimit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var inputBytes = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            var routingText = reader.GetString(2);
            var byteLength = Encoding.UTF8.GetByteCount(routingText);
            if (pages.Count > 0
                && inputBytes + byteLength > MaxConsolidationEmbeddingInputUtf8Bytes) break;
            pages.Add(new ConsolidationEmbeddingPage(
                reader.GetGuid(0), reader.GetInt64(1), routingText));
            inputBytes += byteLength;
        }
        return pages;
    }

    internal async Task<bool> ApplyConsolidationEmbeddingsAsync(
        MaintenanceRun run,
        IReadOnlyList<ConsolidationEmbeddingPage> pages,
        IReadOnlyList<IReadOnlyList<float[]>> embeddings,
        string providerIdentity,
        string model,
        int dimensions,
        byte[] providerFingerprint,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate || run.TargetRevision is null
            || pages.Count == 0
            || pages.Count != embeddings.Count || pages.Select(page => page.PageId).Distinct().Count()
                != pages.Count || pages.Any(page => page.Revision > run.TargetRevision.Value)
            || providerFingerprint.Length != 32
            || embeddings.Any(chunks => chunks.Count is < 1 or > HarnessProviderLimits.MaxEmbeddingChunks
                || chunks.Any(value => value.Length != dimensions || value.Any(component => !float.IsFinite(component))))) return false;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        if (!await EmbeddingIndexProfile.LockCurrentAsync(connection, transaction, providerFingerprint, cancellationToken))
            throw new ConsolidationProjectionChangedException();
        await using (var guard = new NpgsqlCommand("""
            SELECT id,revision FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent
                AND id=ANY(@ids) ORDER BY id FOR SHARE;
            """, connection, transaction))
        {
            guard.Parameters.AddWithValue("owner", run.OwnerUserId); guard.Parameters.AddWithValue("agent", run.AgentId);
            guard.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, pages.Select(page => page.PageId).ToArray());
            var revisions = pages.ToDictionary(page => page.PageId, page => page.Revision); var found = 0;
            await using var reader = await guard.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            { if (revisions[reader.GetGuid(0)] != reader.GetInt64(1)) throw new ConsolidationProjectionChangedException(); found++; }
            if (found != pages.Count) throw new ConsolidationProjectionChangedException();
        }
        for (var index = 0; index < pages.Count; index++)
        {
            await using var update = new NpgsqlCommand("""
                UPDATE memory_consolidation_page_state state
                SET embedding=@embedding::public.vector,
                    embedding_provider=@embedding_provider,
                    embedding_model=@embedding_model,
                    embedding_dimensions=@embedding_dimensions,
                    embedding_revision=@revision,
                    embedding_provider_fingerprint=@provider_fingerprint,
                    last_reviewed_revision=LEAST(
                        state.last_reviewed_revision, @revision - 1),
                    last_reviewed_at=NULL,
                    updated_at=clock_timestamp()
                FROM agent_memory_wiki_pages page
                WHERE state.page_id=@page_id
                  AND state.owner_user_id=@owner_user_id AND state.agent_id=@agent_id
                  AND state.indexed_revision=@revision
                  AND page.id=state.page_id AND page.revision=@revision;
                """, connection, transaction);
            update.Parameters.AddWithValue("page_id", pages[index].PageId);
            update.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            update.Parameters.AddWithValue("agent_id", run.AgentId);
            update.Parameters.AddWithValue("revision", pages[index].Revision);
            update.Parameters.AddWithValue("embedding", MemoryStore.ToVectorLiteral(embeddings[index][0]));
            update.Parameters.AddWithValue("embedding_provider", providerIdentity);
            update.Parameters.AddWithValue("embedding_model", model);
            update.Parameters.AddWithValue("embedding_dimensions", dimensions);
            update.Parameters.AddWithValue("provider_fingerprint", NpgsqlDbType.Bytea, providerFingerprint);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new ConsolidationProjectionChangedException();
            }
            await using (var delete = new NpgsqlCommand("DELETE FROM memory_consolidation_embedding_chunks WHERE page_id=@page", connection, transaction))
            {
                delete.Parameters.AddWithValue("page", pages[index].PageId);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }
            for (var ordinal = 1; ordinal < embeddings[index].Count; ordinal++)
            {
                await using var chunk = new NpgsqlCommand("""
                    INSERT INTO memory_consolidation_embedding_chunks(page_id,owner_user_id,agent_id,provider_fingerprint,dimensions,revision,ordinal,embedding)
                    VALUES(@page,@owner,@agent,@fingerprint,@dimensions,@revision,@ordinal,@embedding::public.vector);
                    """, connection, transaction);
                chunk.Parameters.AddWithValue("page", pages[index].PageId);
                chunk.Parameters.AddWithValue("owner", run.OwnerUserId); chunk.Parameters.AddWithValue("agent", run.AgentId);
                chunk.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, providerFingerprint);
                chunk.Parameters.AddWithValue("dimensions", dimensions); chunk.Parameters.AddWithValue("revision", pages[index].Revision);
                chunk.Parameters.AddWithValue("ordinal", ordinal); chunk.Parameters.AddWithValue("embedding", MemoryStore.ToVectorLiteral(embeddings[index][ordinal]));
                await chunk.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        if (!await AdvanceConsolidationUnitAsync(
                connection, transaction, run, 0, 0, 0, 0, 0, cancellationToken))
            return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<ConsolidationNeighborhood?> LoadConsolidationNeighborhoodAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate || run.TargetRevision is null) return null;
        const string targetSql = """
            SELECT page.id, page.path, page.title, page.markdown,
                   page.created_at, page.updated_at, page.revision,
                   state.content_hash, state.normalized_hash, state.routing_text,
                   state.chunk_offset, state.chunk_keep_page_id,
                   state.chunk_keep_revision, state.chunk_snapshot_revision
            FROM agent_memory_wiki_pages page
            JOIN memory_consolidation_page_state state ON state.page_id=page.id
            WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
              AND page.revision <= @target_revision
              AND state.indexed_revision=page.revision
              AND (state.chunk_offset > 0
                OR state.last_reviewed_revision < page.revision
                OR state.last_reviewed_at IS NULL
                OR state.last_reviewed_at <= @assurance_cutoff)
            ORDER BY (state.chunk_offset > 0) DESC,
                     (state.last_reviewed_revision < page.revision) DESC,
                     state.last_reviewed_at NULLS FIRST,
                     page.updated_at, page.path, page.id
            LIMIT 1;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        ConsolidationPage? target;
        await using (var command = new NpgsqlCommand(targetSql, connection))
        {
            command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            command.Parameters.AddWithValue("agent_id", run.AgentId);
            command.Parameters.AddWithValue("target_revision", run.TargetRevision.Value);
            command.Parameters.AddWithValue("assurance_cutoff",
                run.CutoffAt - ConsolidationAssuranceInterval);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            target = await reader.ReadAsync(cancellationToken)
                ? ReadConsolidationPage(reader)
                : null;
        }
        if (target is null) return null;

        const string candidatesSql = """
            WITH target AS (
                SELECT page.id, page.path, page.title,
                       state.normalized_hash, state.routing_text, state.embedding,
                       state.embedding_provider, state.embedding_model,
                       state.embedding_dimensions, state.embedding_provider_fingerprint,
                       state.embedding_revision, page.revision
                FROM agent_memory_wiki_pages page
                JOIN memory_consolidation_page_state state ON state.page_id=page.id
                WHERE page.id=@target_page_id AND page.owner_user_id=@owner_user_id
                  AND page.agent_id=@agent_id AND page.revision=@target_page_revision
                  AND state.indexed_revision=page.revision
            ), terms AS (
                SELECT string_agg(term, ' | ') AS value
                FROM (
                    SELECT DISTINCT term
                    FROM target,
                         regexp_split_to_table(lower(target.routing_text),
                             '[^[:alnum:]]+') term
                    WHERE char_length(term) >= 3
                    ORDER BY term
                    LIMIT 64
                ) selected
            ), scored AS (
                SELECT page.id, page.path, page.title, page.markdown,
                       page.created_at, page.updated_at, page.revision,
                       state.content_hash, state.normalized_hash, state.routing_text,
                       state.chunk_offset, state.chunk_keep_page_id,
                       state.chunk_keep_revision, state.chunk_snapshot_revision,
                       state.embedding_provider_fingerprint AS source_profile,
                       target.embedding_provider_fingerprint AS target_profile,
                       state.normalized_hash=target.normalized_hash AS exact_match,
                       lower(btrim(page.title))=lower(btrim(target.title)) AS title_match,
                       ts_rank_cd(state.search_vector,
                           to_tsquery('simple', COALESCE(terms.value, ''))) AS lexical_score,
                       CASE WHEN target.embedding IS NOT NULL
                                  AND state.embedding IS NOT NULL
                                  AND state.embedding_provider=target.embedding_provider
                                  AND state.embedding_model=target.embedding_model
                                  AND state.embedding_dimensions=target.embedding_dimensions
                                  AND state.embedding_provider_fingerprint=target.embedding_provider_fingerprint
                                  AND state.embedding_revision=page.revision
                                  AND target.embedding_revision=target.revision
                            THEN (SELECT max(1 - (candidate.embedding OPERATOR(public.<=>) reference.embedding))
                                FROM (SELECT state.embedding UNION ALL SELECT embedding FROM memory_consolidation_embedding_chunks WHERE page_id=state.page_id) candidate
                                CROSS JOIN (SELECT target.embedding UNION ALL SELECT embedding FROM memory_consolidation_embedding_chunks WHERE page_id=target.id) reference)
                            ELSE NULL END AS semantic_score
                FROM agent_memory_wiki_pages page
                JOIN memory_consolidation_page_state state ON state.page_id=page.id
                CROSS JOIN target CROSS JOIN terms
                WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
                  AND page.id <> target.id AND page.revision <= @target_revision
                  AND state.indexed_revision=page.revision
            )
            SELECT id, path, title, markdown, created_at, updated_at, revision,
                   content_hash, normalized_hash, routing_text,
                   chunk_offset, chunk_keep_page_id, chunk_keep_revision,
                   chunk_snapshot_revision, semantic_score, source_profile, target_profile
            FROM scored
            WHERE exact_match OR title_match OR lexical_score > 0.01
               OR semantic_score > 0.35
               OR id=@resume_keep_page_id
            ORDER BY (id=@resume_keep_page_id) DESC, exact_match DESC,
                     title_match DESC, semantic_score DESC NULLS LAST,
                     lexical_score DESC, path, id
            LIMIT @limit;
            """;
        var candidates = new List<ConsolidationPage>();
        await using (var command = new NpgsqlCommand(candidatesSql, connection))
        {
            command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            command.Parameters.AddWithValue("agent_id", run.AgentId);
            command.Parameters.AddWithValue("target_revision", run.TargetRevision.Value);
            command.Parameters.AddWithValue("target_page_id", target.Page.Id);
            command.Parameters.AddWithValue("target_page_revision", target.Page.Revision);
            command.Parameters.AddWithValue("resume_keep_page_id", NpgsqlDbType.Uuid,
                (object?)target.ChunkKeepPageId ?? DBNull.Value);
            command.Parameters.AddWithValue("limit", MaxConsolidationNeighbors);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(14) && !double.IsFinite(reader.GetDouble(14)))
                    throw new WikiEmbeddingCorruptionException([
                        new(target.Page.Id, target.Page.Revision, target.ContentHash, reader.GetFieldValue<byte[]>(16)),
                        new(reader.GetGuid(0), reader.GetInt64(6), reader.GetFieldValue<byte[]>(7), reader.GetFieldValue<byte[]>(15))]);
                candidates.Add(ReadConsolidationPage(reader));
            }
        }
        return new ConsolidationNeighborhood(target, candidates);
    }

    internal async Task<bool> ApplyConsolidationReviewAsync(
        MaintenanceRun run,
        IReadOnlyList<MemoryWikiStore.WikiPage> suppliedPages,
        IReadOnlyList<Guid> deletePageIds,
        IReadOnlyList<Guid> reviewedPageIds,
        int ambiguousCount,
        bool providerCallRegistered,
        CancellationToken cancellationToken = default,
        IReadOnlyList<MemoryMaintenanceCoordinator.WikiConsolidationUpdate>? updates = null)
    {
        if (run.Kind != MaintenanceKind.Consolidate || run.TargetRevision is null
            || suppliedPages.Count == 0
            || suppliedPages.Select(page => page.Id).Distinct().Count() != suppliedPages.Count
            || suppliedPages.Any(page => page.Revision > run.TargetRevision.Value)) return false;
        var supplied = suppliedPages.ToDictionary(page => page.Id);
        if (supplied.Values.Any(page => page.Revision <= 0)
            || deletePageIds.Count != deletePageIds.Distinct().Count()
            || reviewedPageIds.Count != reviewedPageIds.Distinct().Count()
            || deletePageIds.Any(id => !supplied.ContainsKey(id))
            || reviewedPageIds.Any(id => !supplied.ContainsKey(id))
            || ambiguousCount < 0
            || (!providerCallRegistered && suppliedPages.Count
                > MaxConsolidationDatabasePagesPerDay - run.DatabasePages)) return false;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await MemoryWikiEditorial.AcquireAsync(connection, transaction, run.OwnerUserId, run.AgentId, cancellationToken);
        await MemoryWikiHistory.SetWriteContextAsync(connection, transaction, WikiWriteCause.Consolidation, cancellationToken,
            maintenanceRunId: run.Id);
        await ValidateConsolidationPagesAsync(
            connection, transaction, run, supplied, cancellationToken);
        updates ??= [];
        if (updates.Count > 3 || updates.Count > 0 && !providerCallRegistered
            || updates.Select(update => update.PageId).Distinct().Count() != updates.Count
            || updates.Any(update => !supplied.ContainsKey(update.PageId) || deletePageIds.Contains(update.PageId)
                || string.IsNullOrWhiteSpace(update.Title) || update.Title.EnumerateRunes().Count() > MemoryWikiValidation.MaxTitleLength
                || !TextBounds.IsPersistable(update.Title) || string.IsNullOrWhiteSpace(update.Markdown)
                || !TextBounds.IsPersistable(update.Markdown) || Encoding.UTF8.GetByteCount(update.Markdown) > 32_768
                || Encoding.UTF8.GetByteCount(supplied[update.PageId].Markdown) > MemoryMaintenanceCoordinator.MaxConsolidationRewriteSourceBytes)) return false;
        var operations = ConsolidationOperations(suppliedPages, deletePageIds, updates);
        await MemoryWikiEditorial.ValidateFinalAsync(connection, transaction, run.OwnerUserId, run.AgentId, operations, false, cancellationToken);
        // A rewrite merges the reviewed pages: a block any of them held keeps its provenance, and a rewritten block's source
        // is unknown (person-established) at the newest time any of them knew (MemoryWikiProvenance).
        var provenance = updates.Count == 0 ? new Dictionary<Guid, MemoryWikiProvenance.PageProvenance>()
            : await MemoryWikiProvenance.LoadAsync(connection, transaction, run.OwnerUserId, run.AgentId, supplied.Keys, cancellationToken);
        var pool = provenance.Values.SelectMany(page => page.Pairs).ToArray();
        var rewriter = new MemoryWikiProvenance.BlockSource(MemoryWikiProvenance.Unknown, null, null, null,
            pool.Select(pair => pair.Source.At).DefaultIfEmpty(DateTime.UtcNow).Max());
        foreach (var update in updates.OrderBy(item => supplied[item.PageId].Path, StringComparer.Ordinal))
        {
            var original = supplied[update.PageId];
            await using var write = new NpgsqlCommand("""
                UPDATE agent_memory_wiki_pages SET title=@title,markdown=@markdown,block_provenance=@provenance::jsonb,
                    updated_at=GREATEST(clock_timestamp(),updated_at+interval '1 microsecond')
                WHERE id=@id AND owner_user_id=@owner AND agent_id=@agent AND revision=@revision RETURNING revision;
                """, connection, transaction);
            write.Parameters.AddWithValue("title", update.Title); write.Parameters.AddWithValue("markdown", update.Markdown);
            write.Parameters.AddWithValue("provenance", MemoryWikiProvenance.Serialize(MemoryWikiProvenance.Carry(pool, update.Markdown, rewriter)));
            write.Parameters.AddWithValue("id", original.Id); write.Parameters.AddWithValue("owner", run.OwnerUserId);
            write.Parameters.AddWithValue("agent", run.AgentId); write.Parameters.AddWithValue("revision", original.Revision);
            if (await write.ExecuteScalarAsync(cancellationToken) is not long revision) throw new ConsolidationProjectionChangedException();
            await using var reviewed = new NpgsqlCommand("""
                UPDATE memory_consolidation_page_state SET last_reviewed_revision=@revision,last_reviewed_at=clock_timestamp(),
                    chunk_offset=0,chunk_keep_page_id=NULL,chunk_keep_revision=NULL,chunk_snapshot_revision=NULL
                WHERE page_id=@id AND owner_user_id=@owner AND agent_id=@agent;
                """, connection, transaction);
            reviewed.Parameters.AddWithValue("revision", revision); reviewed.Parameters.AddWithValue("id", original.Id);
            reviewed.Parameters.AddWithValue("owner", run.OwnerUserId); reviewed.Parameters.AddWithValue("agent", run.AgentId);
            await reviewed.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var id in deletePageIds.Order())
        {
            await using var delete = new NpgsqlCommand("""
                DELETE FROM agent_memory_wiki_pages
                WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
                  AND revision=@revision;
                """, connection, transaction);
            delete.Parameters.AddWithValue("id", id);
            delete.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            delete.Parameters.AddWithValue("agent_id", run.AgentId);
            delete.Parameters.AddWithValue("revision", supplied[id].Revision);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new ConsolidationProjectionChangedException();
        }
        var processed = updates.Count;
        foreach (var id in reviewedPageIds.Except(deletePageIds).Except(updates.Select(update => update.PageId)))
        {
            await using var review = new NpgsqlCommand("""
                UPDATE memory_consolidation_page_state
                SET last_reviewed_revision=@revision,
                    last_reviewed_at=clock_timestamp(),
                    chunk_offset=0, chunk_keep_page_id=NULL,
                    chunk_keep_revision=NULL, chunk_snapshot_revision=NULL,
                    updated_at=clock_timestamp()
                WHERE page_id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
                  AND indexed_revision=@revision;
                """, connection, transaction);
            review.Parameters.AddWithValue("id", id);
            review.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            review.Parameters.AddWithValue("agent_id", run.AgentId);
            review.Parameters.AddWithValue("revision", supplied[id].Revision);
            processed += await review.ExecuteNonQueryAsync(cancellationToken);
        }
        processed += deletePageIds.Count;
        var databasePages = providerCallRegistered ? 0 : supplied.Count;
        if (!await AdvanceConsolidationUnitAsync(
                connection, transaction, run, processed, databasePages,
                Math.Max(0, supplied.Count - 1), ambiguousCount, 0,
                cancellationToken)) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<bool> ApplyConsolidationChunkAsync(
        MaintenanceRun run,
        ConsolidationPage target,
        ConsolidationPage keep,
        bool covered,
        int nextOffset,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate || run.TargetRevision is null
            || target.Page.Id == keep.Page.Id || nextOffset <= target.ChunkOffset
            || nextOffset > target.Page.Markdown.Length
            || target.Page.Revision > run.TargetRevision.Value
            || keep.Page.Revision > run.TargetRevision.Value) return false;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await MemoryWikiEditorial.AcquireAsync(connection, transaction, run.OwnerUserId, run.AgentId, cancellationToken);
        await MemoryWikiHistory.SetWriteContextAsync(connection, transaction, WikiWriteCause.Consolidation, cancellationToken,
            maintenanceRunId: run.Id);
        await ValidateConsolidationPagesAsync(connection, transaction, run,
            new[] { target.Page, keep.Page }.ToDictionary(page => page.Id), cancellationToken);

        var finalChunk = nextOffset == target.Page.Markdown.Length;
        var processed = 0;
        var ambiguity = covered ? 0 : 1;
        if (covered && !finalChunk)
        {
            await using var progress = new NpgsqlCommand("""
                UPDATE memory_consolidation_page_state
                SET chunk_offset=@next_offset,
                    chunk_keep_page_id=@keep_page_id,
                    chunk_keep_revision=@keep_revision,
                    chunk_snapshot_revision=@target_revision,
                    updated_at=clock_timestamp()
                WHERE page_id=@target_page_id AND owner_user_id=@owner_user_id
                  AND agent_id=@agent_id AND indexed_revision=@target_page_revision
                  AND chunk_offset=@old_offset
                  AND (@old_offset=0 OR (chunk_keep_page_id=@keep_page_id
                    AND chunk_keep_revision=@keep_revision
                    AND chunk_snapshot_revision=@target_revision));
                """, connection, transaction);
            progress.Parameters.AddWithValue("next_offset", nextOffset);
            progress.Parameters.AddWithValue("keep_page_id", keep.Page.Id);
            progress.Parameters.AddWithValue("keep_revision", keep.Page.Revision);
            progress.Parameters.AddWithValue("target_revision", run.TargetRevision.Value);
            progress.Parameters.AddWithValue("target_page_id", target.Page.Id);
            progress.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            progress.Parameters.AddWithValue("agent_id", run.AgentId);
            progress.Parameters.AddWithValue("target_page_revision", target.Page.Revision);
            progress.Parameters.AddWithValue("old_offset", target.ChunkOffset);
            if (await progress.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new ConsolidationProjectionChangedException();
        }
        else if (covered)
        {
            await MemoryWikiEditorial.ValidateFinalAsync(connection, transaction, run.OwnerUserId, run.AgentId,
                [new(CuratorPageAction.Delete, target.Page.Path, null, null, target.Page.Id, target.Page.UpdatedAt)], false, cancellationToken);
            if (target.ChunkOffset > 0
                && (target.ChunkKeepPageId != keep.Page.Id
                    || target.ChunkKeepRevision != keep.Page.Revision
                    || target.ChunkSnapshotRevision != run.TargetRevision))
                throw new ConsolidationProjectionChangedException();
            await using var delete = new NpgsqlCommand("""
                DELETE FROM agent_memory_wiki_pages
                WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
                  AND revision=@revision;
                """, connection, transaction);
            delete.Parameters.AddWithValue("id", target.Page.Id);
            delete.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            delete.Parameters.AddWithValue("agent_id", run.AgentId);
            delete.Parameters.AddWithValue("revision", target.Page.Revision);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new ConsolidationProjectionChangedException();
            processed = 1;
        }
        else
        {
            await using var retain = new NpgsqlCommand("""
                UPDATE memory_consolidation_page_state
                SET last_reviewed_revision=@revision,
                    last_reviewed_at=clock_timestamp(),
                    chunk_offset=0, chunk_keep_page_id=NULL,
                    chunk_keep_revision=NULL, chunk_snapshot_revision=NULL,
                    updated_at=clock_timestamp()
                WHERE page_id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
                  AND indexed_revision=@revision AND chunk_offset=@old_offset;
                """, connection, transaction);
            retain.Parameters.AddWithValue("id", target.Page.Id);
            retain.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            retain.Parameters.AddWithValue("agent_id", run.AgentId);
            retain.Parameters.AddWithValue("revision", target.Page.Revision);
            retain.Parameters.AddWithValue("old_offset", target.ChunkOffset);
            if (await retain.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new ConsolidationProjectionChangedException();
            processed = 1;
        }
        if (!await AdvanceConsolidationUnitAsync(
                connection, transaction, run, processed, 0, 1, ambiguity, 1,
                cancellationToken)) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<bool> DisableConsolidationEmbeddingsForRunAsync(
        MaintenanceRun run,
        IReadOnlyList<ConsolidationEmbeddingPage> pages,
        ProviderConfig provider,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate || run.TargetRevision is null
            || pages.Count is < 1 or > ConsolidationEmbeddingBatchSize
            || pages.Select(page => page.PageId).Distinct().Count() != pages.Count
            || pages.Any(page => page.Revision <= 0 || page.Revision > run.TargetRevision.Value)
            || !provider.VisibleTo(run.OwnerUserId) || !provider.Enabled) return false;
        var fingerprint = EmbeddingIndexProfile.Fingerprint(provider);
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        if (!await EmbeddingIndexProfile.LockCurrentAsync(connection, transaction, fingerprint, cancellationToken))
            throw new ConsolidationProjectionChangedException();
        var expected = pages.ToDictionary(page => page.PageId);
        await using (var sources = new NpgsqlCommand("""
            SELECT id,revision FROM agent_memory_wiki_pages
            WHERE owner_user_id=@owner AND agent_id=@agent AND id=ANY(@pages)
            ORDER BY id FOR SHARE;
            """, connection, transaction))
        {
            sources.Parameters.AddWithValue("owner", run.OwnerUserId); sources.Parameters.AddWithValue("agent", run.AgentId);
            sources.Parameters.AddWithValue("pages", pages.Select(page => page.PageId).ToArray());
            var matched = 0;
            await using var reader = await sources.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            { if (expected[reader.GetGuid(0)].Revision != reader.GetInt64(1)) throw new ConsolidationProjectionChangedException(); matched++; }
            if (matched != pages.Count) throw new ConsolidationProjectionChangedException();
        }
        await using (var index = new NpgsqlCommand("""
            SELECT page_id,indexed_revision,routing_text FROM memory_consolidation_page_state
            WHERE owner_user_id=@owner AND agent_id=@agent AND page_id=ANY(@pages)
            ORDER BY page_id FOR SHARE;
            """, connection, transaction))
        {
            index.Parameters.AddWithValue("owner", run.OwnerUserId); index.Parameters.AddWithValue("agent", run.AgentId);
            index.Parameters.AddWithValue("pages", pages.Select(page => page.PageId).ToArray());
            var matched = 0;
            await using var reader = await index.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var page = expected[reader.GetGuid(0)];
                if (page.Revision != reader.GetInt64(1) || page.RoutingText != reader.GetString(2))
                    throw new ConsolidationProjectionChangedException();
                matched++;
            }
            if (matched != pages.Count) throw new ConsolidationProjectionChangedException();
        }
        await using (var disable = new NpgsqlCommand("""
            UPDATE memory_maintenance_runs
            SET embedding_unavailable=TRUE, failed_embedding_profile_fingerprint=@fingerprint,
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND kind='consolidate' AND status='processing' AND lease_id=@lease_id;
            """, connection, transaction))
        {
            AddScopeParameters(disable, run);
            // A failure belongs to this attempt (timeout included), not to the space.
            disable.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, EmbeddingIndexProfile.AttemptFingerprint(provider));
            if (await disable.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        if (!await AdvanceConsolidationUnitAsync(
                connection, transaction, run, 0, 0, 0, 0, 0, cancellationToken))
            return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<bool> ResetStaleConsolidationChunkAsync(
        MaintenanceRun run,
        Guid pageId,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate) return false;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await using (var reset = new NpgsqlCommand("""
            UPDATE memory_consolidation_page_state
            SET chunk_offset=0, chunk_keep_page_id=NULL,
                chunk_keep_revision=NULL, chunk_snapshot_revision=NULL,
                updated_at=clock_timestamp()
            WHERE page_id=@page_id AND owner_user_id=@owner_user_id
              AND agent_id=@agent_id AND chunk_offset > 0;
            """, connection, transaction))
        {
            reset.Parameters.AddWithValue("page_id", pageId);
            reset.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            reset.Parameters.AddWithValue("agent_id", run.AgentId);
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }
        if (!await AdvanceConsolidationUnitAsync(
                connection, transaction, run, 0, 1, 0, 0, 0, cancellationToken))
            return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal Task<bool> CompleteAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default) =>
        run.Kind == MaintenanceKind.Consolidate
            ? CompleteConsolidationAsync(run, cancellationToken)
            : TransitionAsync(run, """
            UPDATE memory_maintenance_runs
            SET status = 'succeeded', completed_at = clock_timestamp(), locked_at = NULL,
                lease_id = NULL, attempts = 0, last_error = NULL,
                updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    private async Task<bool> CompleteConsolidationAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await using (var ensureState = new NpgsqlCommand("""
            INSERT INTO agent_memory_wiki_state (owner_user_id, agent_id)
            VALUES (@owner_user_id, @agent_id)
            ON CONFLICT (owner_user_id, agent_id) DO NOTHING;
            """, connection, transaction))
        {
            ensureState.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            ensureState.Parameters.AddWithValue("agent_id", run.AgentId);
            await ensureState.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var command = new NpgsqlCommand("""
            WITH completed AS (
                UPDATE memory_maintenance_runs
                SET status='succeeded', completed_at=clock_timestamp(), locked_at=NULL,
                    lease_id=NULL, attempts=0, last_error=NULL,
                    consolidation_complete=TRUE, updated_at=clock_timestamp()
                WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
                  AND kind='consolidate' AND status='processing' AND lease_id=@lease_id
                RETURNING target_revision
            )
            UPDATE agent_memory_wiki_state state
            SET last_consolidated_revision=GREATEST(
                    state.last_consolidated_revision,
                    CASE WHEN completed.target_revision IS NULL
                    THEN state.last_consolidated_revision
                    WHEN EXISTS (
                        SELECT 1 FROM agent_memory_wiki_pages page
                        WHERE page.owner_user_id=state.owner_user_id
                          AND page.agent_id=state.agent_id
                          AND page.revision > completed.target_revision)
                    THEN completed.target_revision
                    ELSE state.current_revision END),
                last_full_sweep_at=clock_timestamp(), updated_at=clock_timestamp()
            FROM completed
            WHERE state.owner_user_id=@owner_user_id AND state.agent_id=@agent_id;
            """, connection, transaction))
        {
            AddScopeParameters(command, run);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<bool> ResetFailureStreakAfterBenignConsolidationRaceAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate) return false;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE memory_maintenance_runs
            SET attempts=0, last_error=NULL, locked_at=clock_timestamp(),
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND kind='consolidate' AND status='processing' AND lease_id=@lease_id;
            """, connection);
        AddScopeParameters(command, run);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    internal Task<bool> ReleaseAsync(MaintenanceRun run, CancellationToken cancellationToken = default) =>
        TransitionAsync(run, """
            UPDATE memory_maintenance_runs
            SET status = 'pending', available_at = clock_timestamp(), locked_at = NULL,
                lease_id = NULL, updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    // Provider-load deferral is not a failure: the run returns to pending for a
    // later recheck without consuming an attempt.
    internal Task<bool> DeferAsync(MaintenanceRun run, TimeSpan delay,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(run, """
            UPDATE memory_maintenance_runs
            SET status = 'pending', available_at = clock_timestamp() + @delay, locked_at = NULL,
                lease_id = NULL, updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken, delay: delay);

    internal Task<bool> CloseExhaustedConsolidationWindowAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default) =>
        run.Kind != MaintenanceKind.Consolidate
            ? Task.FromResult(false)
            : TransitionAsync(run, """
            UPDATE memory_maintenance_runs
            SET status='succeeded', completed_at=clock_timestamp(), locked_at=NULL,
                lease_id=NULL, attempts=0, updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner_user_id AND agent_id=@agent_id
              AND kind='consolidate' AND status='processing' AND lease_id=@lease_id
              AND (provider_calls >= provider_call_limit
                OR database_pages >= @database_page_limit);
            """, cancellationToken, MaxConsolidationDatabasePagesPerDay);

    internal async Task<bool> FailOrRetryAsync(
        MaintenanceRun run,
        string error,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE memory_maintenance_runs
            SET status = CASE
                    WHEN attempts + 1 >= @maximum_attempts THEN 'failed'
                    WHEN kind='consolidate' AND provider_calls >= provider_call_limit
                        THEN 'succeeded'
                    ELSE 'pending'
                END,
                attempts = attempts + 1,
                completed_at = CASE
                    WHEN (kind='consolidate' AND provider_calls >= provider_call_limit)
                      OR attempts + 1 >= @maximum_attempts THEN clock_timestamp()
                    ELSE NULL
                END,
                available_at = CASE
                    WHEN (kind='consolidate' AND provider_calls >= provider_call_limit)
                      OR attempts + 1 >= @maximum_attempts THEN available_at
                    ELSE clock_timestamp()
                        + make_interval(secs => LEAST(900, (attempts + 1) * 30))
                END,
                locked_at = NULL, lease_id = NULL, last_error = @error,
                updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        AddScopeParameters(command, run);
        command.Parameters.AddWithValue("error",
            TextBounds.BoundDiagnostic(error, 1_000));
        command.Parameters.AddWithValue("maximum_attempts", MaxAttempts);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // One round trip for the whole maintenance status (GetStatusAsync).
    internal static readonly string StatusSql = $"""
        SELECT EXISTS (SELECT 1 FROM agents WHERE id = @agent_id AND owner_user_id = @owner_user_id);
        SELECT
          (SELECT count(*) FROM agent_memory_wiki_pages page
           WHERE page.owner_user_id = @owner_user_id AND page.agent_id = @agent_id),
          -- The backlog is summed from the transcript statement's one pass over the messages.
          0::bigint,
          (SELECT max(completed_at) FROM memory_maintenance_runs
           WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
             AND kind = 'dream' AND status = 'succeeded'),
          (SELECT max(completed_at) FROM memory_maintenance_runs
           WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
             AND kind = 'consolidate' AND status = 'succeeded'),
          (SELECT count(*) FROM memory_dream_pages page
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND page.completed_at IS NULL),
          (SELECT count(*) FROM memory_dream_pages page
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND page.completed_at IS NULL
             AND page.available_at > clock_timestamp()),
          (SELECT count(*) FROM memory_dream_pages page
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND page.completed_at IS NULL AND page.current_stage=1),
          (SELECT count(*) FROM memory_dream_pages page
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND page.completed_at IS NULL AND page.current_stage=2),
          (SELECT count(DISTINCT conversation_id)
           FROM memory_maintenance_runs active
           WHERE active.owner_user_id=@owner_user_id AND active.agent_id=@agent_id
             AND active.kind='dream' AND active.conversation_id IS NOT NULL
             AND active.status IN ('pending','processing')),
          -- Messages the memory review skipped; a skill-review skip (stage 2) leaves the message memory-reviewed.
          (SELECT count(*) FROM memory_dream_receipts receipt
           WHERE receipt.owner_user_id=@owner_user_id AND receipt.agent_id=@agent_id
             AND receipt.stage=1 AND receipt.outcome='unprocessable'),
          (SELECT count(*) FROM memory_write_candidates pending
           WHERE pending.owner_user_id=@owner_user_id AND pending.agent_id=@agent_id
             AND pending.status IN ('pending','processing')) >= @candidate_hold,
          (SELECT count(*) FROM memory_index_jobs job
           JOIN messages message ON message.id=job.source_message_id
           JOIN conversations conversation ON conversation.id=message.conversation_id
           WHERE conversation.owner_user_id=@owner_user_id AND conversation.agent_id=@agent_id
             AND job.quarantined_at IS NOT NULL);
        SELECT DISTINCT ON (kind)
               kind, conversation_id, status, cutoff_at, provider_calls, processed_count, skipped_count,
               attempts, available_at, last_error, created_at, updated_at, completed_at,
               target_revision, target_page_count, provider_call_limit, database_pages,
               candidate_count, ambiguous_count, chunk_count,
               consolidation_complete, embedding_unavailable
        FROM memory_maintenance_runs
        WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
        ORDER BY kind, created_at DESC, id DESC;
        -- One pass over the agent's completed turns that the memory review has not recorded gives each
        -- conversation's backlog (the three former per-conversation walks of the same messages were this
        -- one). The listed page of conversations is cut before the per-conversation reads below.
        WITH pending AS MATERIALIZED (
            SELECT message.conversation_id, count(*) AS backlog
            FROM messages message
            JOIN conversations scoped
              ON scoped.id=message.conversation_id AND scoped.owner_user_id=message.owner_user_id
            LEFT JOIN runs source_run ON source_run.id=message.run_id
            WHERE message.owner_user_id=@owner_user_id
              AND scoped.agent_id=@agent_id
              AND message.role IN ('user','assistant')
              AND {TranscriptVisibility.MessageSql("message")}
              AND {DreamMessageEligibleSql("message", "source_run", "'infinity'::timestamptz")}
              AND NOT EXISTS (SELECT 1 FROM memory_dream_receipts receipt
                WHERE receipt.source_message_id=message.id AND receipt.stage=1
                  AND receipt.projection_version=@projection_version)
            GROUP BY message.conversation_id
        ), listed AS MATERIALIZED (
            SELECT conversation.id, conversation.title, COALESCE(pending.backlog, 0) AS backlog,
                   -- Every conversation with backlog qualifies before the limit, so this is the agent's backlog.
                   COALESCE(sum(pending.backlog) OVER (), 0)::bigint AS agent_backlog
            FROM conversations conversation
            LEFT JOIN pending ON pending.conversation_id=conversation.id
            WHERE conversation.owner_user_id=@owner_user_id
              AND conversation.agent_id=@agent_id
              AND (pending.conversation_id IS NOT NULL
                OR EXISTS (SELECT 1 FROM memory_dream_pages page
                    WHERE page.owner_user_id=@owner_user_id
                      AND page.conversation_id=conversation.id
                      AND page.completed_at IS NULL)
                OR EXISTS (SELECT 1 FROM memory_maintenance_runs active
                    WHERE active.owner_user_id=@owner_user_id
                      AND active.conversation_id=conversation.id
                      AND active.kind='dream' AND active.status IN ('pending','processing')))
            ORDER BY conversation.title, conversation.id
            LIMIT @transcript_limit + 1
        )
        SELECT conversation.id, conversation.title, conversation.backlog,
          (SELECT count(*) FROM memory_dream_pages page
           WHERE page.owner_user_id=@owner_user_id
             AND page.conversation_id=conversation.id
             AND page.completed_at IS NULL),
          (SELECT count(*) FROM memory_dream_pages page
           WHERE page.owner_user_id=@owner_user_id
             AND page.conversation_id=conversation.id
             AND page.completed_at IS NULL AND page.current_stage=1),
          (SELECT count(*) FROM memory_dream_pages page
           WHERE page.owner_user_id=@owner_user_id
             AND page.conversation_id=conversation.id
             AND page.completed_at IS NULL AND page.current_stage=2),
          (SELECT min(page.available_at) FROM memory_dream_pages page
           WHERE page.owner_user_id=@owner_user_id
             AND page.conversation_id=conversation.id
             AND page.completed_at IS NULL),
          (SELECT max(dream.completed_at) FROM memory_maintenance_runs dream
           WHERE dream.owner_user_id=@owner_user_id
             AND dream.conversation_id=conversation.id
             AND dream.kind='dream' AND dream.status='succeeded'),
          (SELECT active.status FROM memory_maintenance_runs active
           WHERE active.owner_user_id=@owner_user_id
             AND active.conversation_id=conversation.id
             AND active.kind='dream' AND active.status IN ('pending','processing')
           ORDER BY active.created_at DESC, active.id DESC LIMIT 1),
          fresh.messages, fresh.first_complete_at,
          latest.status, latest.last_error, COALESCE(latest.completed_at, latest.updated_at),
          schedule.last_assessment_at, schedule.last_failure_at,
          conversation.agent_backlog
        FROM listed conversation
        -- Completed turns that no Dream page or first review holds yet: the evidence the
        -- scheduler's message check finds, each eligible at the first midnight after its turn.
        LEFT JOIN LATERAL (
            SELECT count(*) AS messages,
                   min(GREATEST(message.created_at,
                       COALESCE(source_run.completed_at, message.created_at))) AS first_complete_at
            FROM messages message
            LEFT JOIN runs source_run ON source_run.id=message.run_id
            WHERE message.owner_user_id=@owner_user_id
              AND message.conversation_id=conversation.id
              AND message.role IN ('user','assistant')
              AND {TranscriptVisibility.MessageSql("message")}
              AND {DreamMessageEligibleSql("message", "source_run", "'infinity'::timestamptz")}
              AND NOT EXISTS (SELECT 1 FROM memory_dream_page_messages item
                  WHERE item.source_message_id=message.id)
              AND NOT EXISTS (SELECT 1 FROM memory_dream_receipts receipt
                  WHERE receipt.source_message_id=message.id AND receipt.stage=1)
        ) fresh ON TRUE
        LEFT JOIN LATERAL (
            SELECT run.status, run.last_error, run.completed_at, run.updated_at
            FROM memory_maintenance_runs run
            WHERE run.owner_user_id=@owner_user_id AND run.conversation_id=conversation.id
              AND run.kind='dream'
            ORDER BY run.created_at DESC, run.id DESC LIMIT 1
        ) latest ON TRUE
        -- The scheduler's daily gates (EnsureDueRunsAsync).
        LEFT JOIN LATERAL (
            SELECT max(previous.cutoff_at) FILTER (
                     WHERE previous.status IN ('succeeded','failed')) AS last_assessment_at,
                   max(COALESCE(previous.completed_at, previous.cutoff_at)) FILTER (
                     WHERE previous.status='failed') AS last_failure_at
            FROM memory_maintenance_runs previous
            WHERE previous.owner_user_id=@owner_user_id AND previous.conversation_id=conversation.id
              AND previous.kind='dream'
        ) schedule ON TRUE
        ORDER BY conversation.title, conversation.id;
        SELECT COALESCE(state.current_revision, 0),
               COALESCE(state.last_consolidated_revision, 0),
               state.last_full_sweep_at,
          (SELECT count(*) FROM agent_memory_wiki_pages page
           LEFT JOIN memory_consolidation_page_state indexed ON indexed.page_id=page.id
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND (indexed.page_id IS NULL OR indexed.indexed_revision <> page.revision)),
          (SELECT count(*) FROM agent_memory_wiki_pages page
           LEFT JOIN memory_consolidation_page_state indexed ON indexed.page_id=page.id
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND (indexed.page_id IS NULL
               OR indexed.last_reviewed_revision < page.revision
               OR indexed.last_reviewed_at IS NULL
               OR indexed.last_reviewed_at <= clock_timestamp() - @assurance_interval)),
          (SELECT count(*) FROM agent_memory_wiki_pages page
           JOIN memory_consolidation_page_state indexed ON indexed.page_id=page.id
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND indexed.indexed_revision=page.revision
             AND indexed.embedding_revision=page.revision),
          (SELECT count(*) FROM memory_consolidation_page_state indexed
           WHERE indexed.owner_user_id=@owner_user_id AND indexed.agent_id=@agent_id
             AND indexed.chunk_offset > 0),
          (SELECT min(COALESCE(indexed.last_reviewed_at, page.created_at))
           FROM agent_memory_wiki_pages page
           LEFT JOIN memory_consolidation_page_state indexed ON indexed.page_id=page.id
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND (indexed.page_id IS NULL
               OR indexed.last_reviewed_revision < page.revision
               OR indexed.last_reviewed_at IS NULL
               OR indexed.last_reviewed_at <= clock_timestamp() - @assurance_interval)),
          (SELECT count(*) FROM agent_memory_wiki_pages page
           WHERE page.owner_user_id=@owner_user_id AND page.agent_id=@agent_id
             AND page.updated_at >= clock_timestamp() - interval '7 days'),
          (SELECT count(*) FROM memory_consolidation_page_state indexed
           WHERE indexed.owner_user_id=@owner_user_id AND indexed.agent_id=@agent_id
             AND indexed.last_reviewed_at >= clock_timestamp() - interval '7 days')
        FROM (SELECT 1) singleton
        LEFT JOIN agent_memory_wiki_state state
          ON state.owner_user_id=@owner_user_id AND state.agent_id=@agent_id;
        """;

    internal async Task<MaintenanceStatus> GetStatusAsync(
        Guid ownerUserId,
        Guid agentId,
        CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(StatusSql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("projection_version", AttachmentIndexProjection.Version);
        command.Parameters.AddWithValue("assurance_interval", ConsolidationAssuranceInterval);
        command.Parameters.AddWithValue("candidate_hold", DreamCandidateHoldLimit);
        command.Parameters.AddWithValue("transcript_limit", MaxStatusTranscripts);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return new MaintenanceStatus(
            false, 0, 0, null, null, 0, 0, 0, 0, 0, [], []);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var pageCount = reader.GetInt64(0);
        var backlog = reader.GetInt64(1);
        DateTime? lastDreamSuccess = reader.IsDBNull(2) ? null : reader.GetDateTime(2);
        DateTime? lastConsolidationSuccess = reader.IsDBNull(3) ? null : reader.GetDateTime(3);
        var pendingPages = reader.GetInt64(4);
        var delayedPages = reader.GetInt64(5);
        var stageOnePages = reader.GetInt64(6);
        var stageTwoPages = reader.GetInt64(7);
        var activeTranscripts = reader.GetInt64(8);
        var unprocessableMessages = reader.GetInt64(9);
        var heldForCuration = reader.GetBoolean(10);
        var quarantinedIndexSources = reader.GetInt64(11);
        await reader.NextResultAsync(cancellationToken);
        var runs = new List<MaintenanceRunStatus>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var kind = reader.GetString(0);
            runs.Add(new MaintenanceRunStatus(kind,
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2), reader.GetDateTime(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7),
                reader.GetDateTime(8), reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.GetDateTime(10), reader.GetDateTime(11),
                reader.IsDBNull(12) ? null : reader.GetDateTime(12),
                reader.IsDBNull(13) ? null : reader.GetInt64(13), reader.GetInt32(14),
                reader.GetInt32(15), reader.GetInt32(16), reader.GetInt32(17),
                reader.GetInt32(18), reader.GetInt32(19), reader.GetBoolean(20),
                reader.GetBoolean(21)));
        }
        await reader.NextResultAsync(cancellationToken);
        var transcripts = new List<DreamTranscriptStatus>();
        while (await reader.ReadAsync(cancellationToken))
        {
            transcripts.Add(new DreamTranscriptStatus(
                reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetDateTime(6),
                reader.IsDBNull(7) ? null : reader.GetDateTime(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? 0 : reader.GetInt64(9),
                reader.IsDBNull(10) ? null : reader.GetDateTime(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetDateTime(13),
                reader.IsDBNull(14) ? null : reader.GetDateTime(14),
                reader.IsDBNull(15) ? null : reader.GetDateTime(15)));
            backlog = reader.GetInt64(16);
        }
        var transcriptsTruncated = transcripts.Count > MaxStatusTranscripts;
        if (transcriptsTruncated) transcripts.RemoveAt(transcripts.Count - 1);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var consolidation = new ConsolidationStatus(
            reader.GetInt64(0), reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetDateTime(2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetDateTime(7),
            reader.GetInt64(8), reader.GetInt64(9));
        return new MaintenanceStatus(
            true, pageCount, backlog, lastDreamSuccess, lastConsolidationSuccess,
            pendingPages, delayedPages, stageOnePages, stageTwoPages,
            activeTranscripts, runs, transcripts, consolidation,
            unprocessableMessages, heldForCuration, transcriptsTruncated, quarantinedIndexSources);
    }

    private static async Task<(int Inserted, int Unprocessable)> InsertReceiptsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRun run,
        DreamPage page,
        CancellationToken cancellationToken)
    {
        int unprocessable;
        await using (var skipped = new NpgsqlCommand("""
            SELECT count(*)::integer FROM memory_dream_receipts
            WHERE source_message_id=ANY(@message_ids) AND stage=@stage
              AND page_id=@page_id AND outcome='unprocessable';
            """, connection, transaction))
        {
            // Receipts have no page_id index; the (source_message_id, stage) key serves this.
            skipped.Parameters.AddWithValue("message_ids", page.Messages.Select(message => message.Id).ToArray());
            skipped.Parameters.AddWithValue("page_id", page.Id);
            skipped.Parameters.AddWithValue("stage", page.Stage);
            unprocessable = (int)(await skipped.ExecuteScalarAsync(cancellationToken))!;
        }
        // One statement for the page's receipts, in page order (as the former per-message
        // statements were), instead of one round trip per member under the lease.
        await using var command = new NpgsqlCommand("""
            INSERT INTO memory_dream_receipts (
                source_message_id, owner_user_id, agent_id, maintenance_run_id,
                outcome, content_hash, projection_version, stage, page_id)
            SELECT message.id, @owner_user_id, @agent_id, @run_id,
                   'processed', member.content_hash, @projection_version, @stage, @page_id
            FROM unnest(@message_ids, @content_hashes) WITH ORDINALITY
                AS member(message_id, content_hash, ordinal)
            JOIN messages message
              ON message.id = member.message_id
             AND message.owner_user_id = @owner_user_id
            JOIN conversations conversation
              ON conversation.id = message.conversation_id
             AND conversation.owner_user_id = message.owner_user_id
             AND conversation.agent_id = @agent_id
            ORDER BY member.ordinal
            ON CONFLICT (source_message_id, stage) DO NOTHING;
            """, connection, transaction);
        command.Parameters.AddWithValue("message_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
            page.Messages.Select(message => message.Id).ToArray());
        command.Parameters.AddWithValue("content_hashes", NpgsqlDbType.Array | NpgsqlDbType.Bytea,
            page.Messages.Select(message => SHA256.HashData(Encoding.UTF8.GetBytes(message.Content))).ToArray());
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("run_id", run.Id);
        command.Parameters.AddWithValue("stage", page.Stage);
        command.Parameters.AddWithValue("page_id", page.Id);
        command.Parameters.AddWithValue(
            "projection_version", AttachmentIndexProjection.Version);
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken);
        return (inserted, unprocessable);
    }

    private async Task<bool> ValidateDreamPageMessagesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRun run,
        IReadOnlyList<DreamMessage> supplied,
        CancellationToken cancellationToken)
    {
        var current = new List<DreamMessage>();
        await using (var command = new NpgsqlCommand($"""
            SELECT message.id, message.conversation_id, message.role,
                   message.content, message.created_at, message.run_id,
                   {DreamOriginSql}
            FROM messages message
            JOIN conversations conversation
              ON conversation.id=message.conversation_id
             AND conversation.owner_user_id=message.owner_user_id
             AND conversation.agent_id=@agent_id
            LEFT JOIN runs source_run
              ON source_run.id=message.run_id
             AND source_run.owner_user_id=message.owner_user_id
             AND source_run.conversation_id=message.conversation_id
            WHERE message.id=ANY(@message_ids)
              AND message.owner_user_id=@owner_user_id
              AND message.conversation_id=@conversation_id
              AND message.role IN ('user','assistant')
              AND {TranscriptVisibility.MessageSql("message")}
              AND {DreamMessageEligibleSql("message", "source_run", "@eligible_before")}
              AND NOT EXISTS (SELECT 1 FROM memory_dream_page_messages item
                              WHERE item.source_message_id=message.id)
              AND NOT EXISTS (SELECT 1 FROM memory_dream_receipts receipt
                              WHERE receipt.source_message_id=message.id AND receipt.stage=1)
            ORDER BY message.created_at, message.id
            FOR UPDATE OF message;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("message_ids", supplied.Select(message => message.Id).ToArray());
            command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            command.Parameters.AddWithValue("agent_id", run.AgentId);
            command.Parameters.AddWithValue("conversation_id", run.ConversationId!.Value);
            command.Parameters.AddWithValue("eligible_before", run.CutoffAt);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                current.Add(new DreamMessage(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                    reader.GetString(3), reader.GetDateTime(4),
                    reader.IsDBNull(5) ? null : reader.GetGuid(5))
                { Origin = reader.GetString(6) });
        }
        if (current.Count != supplied.Count) return false;

        var attachments = current.ToDictionary(message => message.Id,
            _ => new List<AttachmentIndexSource>());
        await using (var command = new NpgsqlCommand($"""
            SELECT message_id, original_file_name, kind, media_type, byte_length,
                   encode(sha256, 'hex'),
                   {AttachmentSql.TextPrefix},
                   byte_length > @text_prefix_bytes
            FROM message_attachments a
            WHERE message_id=ANY(@message_ids)
            ORDER BY message_id, ordinal, id
            FOR SHARE;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("message_ids", current.Select(message => message.Id).ToArray());
            command.Parameters.AddWithValue("text_prefix_bytes",
                AttachmentIndexProjection.MaxTextBytesPerAttachment);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!attachments.TryGetValue(reader.GetGuid(0), out var sources)) return false;
                sources.Add(AttachmentIndexSource.Read(reader, 1));
            }
        }

        for (var index = 0; index < current.Count; index++)
        {
            var projected = current[index] with
            {
                Content = AttachmentIndexProjection.Build(
                    current[index].Content, attachments[current[index].Id], DreamSizing.AttachmentTextBytes)
            };
            // A message's tool outline is attached by the coordinator for sizing and both stages' source; it is not
            // stored transcript, so it is not part of the comparison (comparing it refused every page holding an
            // assistant reply that used tools, and the run was released and reclaimed in a loop).
            if (projected != supplied[index] with { Tools = null }) return false;
        }
        return true;
    }

    // True when a member of the memory_dream_pages row aliased pageAlias was hidden by a rewind.
    private static string HiddenPageMemberSql(string pageAlias) => $"""
        EXISTS (SELECT 1 FROM memory_dream_page_messages hidden_item
                JOIN messages hidden_message ON hidden_message.id=hidden_item.source_message_id
                WHERE hidden_item.page_id={pageAlias}.id
                  AND NOT {TranscriptVisibility.MessageSql("hidden_message")})
        """;

    // Hidden members are reported, never returned: the caller retracts the page instead.
    private static async Task<(IReadOnlyList<DreamMessage> Messages, bool AnyHidden)> LoadPageMessagesAsync(
        NpgsqlConnection connection,
        Guid pageId,
        CancellationToken cancellationToken)
    {
        var messages = new List<DreamMessage>();
        var anyHidden = false;
        await using (var command = new NpgsqlCommand($"""
            SELECT message.id, message.conversation_id, message.role,
                   message.content, message.created_at, message.run_id, {DreamOriginSql},
                   {TranscriptVisibility.MessageSql("message")}
            FROM memory_dream_page_messages item
            JOIN messages message ON message.id=item.source_message_id
            WHERE item.page_id=@page
            ORDER BY item.ordinal;
            """, connection))
        {
            command.Parameters.AddWithValue("page", pageId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.GetBoolean(7))
                {
                    anyHidden = true;
                    continue;
                }
                messages.Add(new DreamMessage(reader.GetGuid(0), reader.GetGuid(1),
                    reader.GetString(2), reader.GetString(3), reader.GetDateTime(4),
                    reader.IsDBNull(5) ? null : reader.GetGuid(5))
                { Origin = reader.GetString(6) });
            }
        }
        if (anyHidden || messages.Count == 0) return ([], anyHidden);
        return (await ProjectDreamAttachmentsAsync(connection, messages, cancellationToken), false);
    }

    // Both stage-one batches and persisted Dream pages use this exact ordered
    // attachment projection. Selection, ownership and connection lifetime stay
    // with the caller; only the common attachment read/build step is shared.
    private static async Task<IReadOnlyList<DreamMessage>> ProjectDreamAttachmentsAsync(
        NpgsqlConnection connection, IReadOnlyList<DreamMessage> messages,
        CancellationToken cancellationToken)
    {
        var attachments = messages.ToDictionary(message => message.Id,
            _ => new List<AttachmentIndexSource>());
        await using var attachmentCommand = new NpgsqlCommand($"""
            SELECT message_id, original_file_name, kind, media_type, byte_length,
                   encode(sha256, 'hex'),
                   {AttachmentSql.TextPrefix},
                   byte_length > @text_prefix_bytes
            FROM message_attachments a
            WHERE message_id = ANY(@message_ids)
            ORDER BY message_id, ordinal, id;
            """, connection);
        attachmentCommand.Parameters.AddWithValue("message_ids", messages.Select(message => message.Id).ToArray());
        attachmentCommand.Parameters.AddWithValue("text_prefix_bytes",
            AttachmentIndexProjection.MaxTextBytesPerAttachment);
        await using var attachmentReader = await attachmentCommand.ExecuteReaderAsync(cancellationToken);
        while (await attachmentReader.ReadAsync(cancellationToken))
        {
            if (!attachments.TryGetValue(attachmentReader.GetGuid(0), out var sources)) continue;
            sources.Add(AttachmentIndexSource.Read(attachmentReader, 1));
        }
        return messages.Select(message => message with
        {
            Content = AttachmentIndexProjection.Build(message.Content, attachments[message.Id], DreamSizing.AttachmentTextBytes)
        }).ToArray();
    }

    private static async Task<bool> LockLeaseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRun run,
        CancellationToken cancellationToken)
    {
        // Deleters lock the owner, agent or conversation first (FOR UPDATE), then cascade into
        // this run row, Dream pages and messages; a message's BEFORE DELETE trigger deletes its
        // page. Maintenance writes need key shares on those parents (the FKs of pages, receipts,
        // candidates and Wiki rows), so they are taken here, in the deleters' order (owner,
        // agent, conversation) and before the run row, while this transaction holds nothing a
        // deleter needs: a deleter that got there first is waited for without a cycle (the run
        // row is then gone), and a later deleter waits for this short transaction. Owner
        // registry writers (users FOR NO KEY UPDATE, then message edits or provider changes) are
        // ordered the same way, and do not conflict with this key share.
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM users WHERE id = @owner_user_id FOR KEY SHARE;
            SELECT 1 FROM agents WHERE id = @agent_id AND owner_user_id = @owner_user_id
            FOR KEY SHARE;
            SELECT 1 FROM conversations
            WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            FOR KEY SHARE;
            SELECT id FROM memory_maintenance_runs
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id
            FOR UPDATE;
            """, connection, transaction);
        AddScopeParameters(command, run);
        command.Parameters.AddWithValue("conversation_id", NpgsqlDbType.Uuid,
            (object?)run.ConversationId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        for (var result = 0; result < 3; result++)
            if (!await reader.NextResultAsync(cancellationToken))
                throw new InvalidOperationException("The maintenance lease lock returned too few results.");
        return await reader.ReadAsync(cancellationToken);
    }

    private static ConsolidationPage ReadConsolidationPage(NpgsqlDataReader reader) => new(
        new MemoryWikiStore.WikiPage(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetDateTime(4), reader.GetDateTime(5),
            reader.GetInt64(6)),
        reader.GetFieldValue<byte[]>(7), reader.GetFieldValue<byte[]>(8),
        reader.GetString(9), reader.GetInt32(10),
        reader.IsDBNull(11) ? null : reader.GetGuid(11),
        reader.IsDBNull(12) ? null : reader.GetInt64(12),
        reader.IsDBNull(13) ? null : reader.GetInt64(13));

    private static async Task ValidateConsolidationPagesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRun run,
        IReadOnlyDictionary<Guid, MemoryWikiStore.WikiPage> supplied,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, revision, updated_at
            FROM agent_memory_wiki_pages
            WHERE id=ANY(@ids) AND owner_user_id=@owner_user_id AND agent_id=@agent_id
            FOR UPDATE;
            """, connection, transaction);
        command.Parameters.AddWithValue("ids", supplied.Keys.ToArray());
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        var matched = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!supplied.TryGetValue(reader.GetGuid(0), out var page)
                || page.Revision != reader.GetInt64(1)
                || page.UpdatedAt != reader.GetDateTime(2))
            {
                await reader.DisposeAsync();
                throw new ConsolidationProjectionChangedException();
            }
            matched++;
        }
        if (matched != supplied.Count)
        {
            await reader.DisposeAsync();
            throw new ConsolidationProjectionChangedException();
        }
    }

    private static async Task<bool> AdvanceConsolidationUnitAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRun run,
        int processed,
        int databasePages,
        int candidateCount,
        int ambiguousCount,
        int chunkCount,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE memory_maintenance_runs
            SET status = CASE
                    WHEN provider_calls >= provider_call_limit
                      OR database_pages + @database_pages >= @database_page_limit
                    THEN 'succeeded' ELSE 'pending' END,
                processed_count = processed_count + @processed,
                database_pages = database_pages + @database_pages,
                candidate_count = candidate_count + @candidate_count,
                ambiguous_count = ambiguous_count + @ambiguous_count,
                chunk_count = chunk_count + @chunk_count,
                completed_at = CASE
                    WHEN provider_calls >= provider_call_limit
                      OR database_pages + @database_pages >= @database_page_limit
                    THEN clock_timestamp() ELSE NULL END,
                available_at = clock_timestamp(), locked_at = NULL, lease_id = NULL,
                attempts = 0, last_error = NULL, updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND kind='consolidate' AND status = 'processing' AND lease_id = @lease_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("processed", processed);
        command.Parameters.AddWithValue("database_pages", databasePages);
        command.Parameters.AddWithValue("database_page_limit",
            MaxConsolidationDatabasePagesPerDay);
        command.Parameters.AddWithValue("candidate_count", candidateCount);
        command.Parameters.AddWithValue("ambiguous_count", ambiguousCount);
        command.Parameters.AddWithValue("chunk_count", chunkCount);
        AddScopeParameters(command, run);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task<bool> TransitionAsync(
        MaintenanceRun run,
        string sql,
        CancellationToken cancellationToken,
        int? databasePageLimit = null,
        TimeSpan? delay = null)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, run.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        AddScopeParameters(command, run);
        if (databasePageLimit is not null)
            command.Parameters.AddWithValue("database_page_limit", databasePageLimit.Value);
        if (delay is not null)
            command.Parameters.AddWithValue("delay", delay.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static void AddScopeParameters(NpgsqlCommand command, MaintenanceRun run)
    {
        command.Parameters.AddWithValue("id", run.Id);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("lease_id", run.LeaseId);
    }

    internal enum MaintenanceKind { Dream, Consolidate }
    internal sealed record MaintenanceRun(
        Guid Id, Guid OwnerUserId, Guid AgentId, Guid? ConversationId,
        MaintenanceKind Kind,
        DateTime CutoffAt, int ProviderCalls,
        int ProcessedCount, int SkippedCount, int Attempts, Guid LeaseId,
        long? TargetRevision = null, int TargetPageCount = 0,
        int ProviderCallLimit = BaselineConsolidationProviderCalls,
        int DatabasePages = 0, int CandidateCount = 0,
        int AmbiguousCount = 0, int ChunkCount = 0,
        bool ConsolidationComplete = false,
        bool EmbeddingUnavailable = false)
    {
        internal MaintenanceRun(
            Guid id, Guid ownerUserId, Guid agentId, MaintenanceKind kind,
            DateTime cutoffAt, int providerCalls,
            int processedCount, int skippedCount, int attempts, Guid leaseId)
            : this(id, ownerUserId, agentId, null, kind, cutoffAt,
                providerCalls, processedCount, skippedCount, attempts, leaseId)
        {
        }
    }
    internal sealed record DreamMessage(
        Guid Id, Guid ConversationId, string Role, string Content, DateTime CreatedAt,
        Guid? RunId = null)
    {
        internal string Origin { get; init; } = Role == "user" ? "user_request" : "assistant_report";
        internal bool IsHumanEvidence => Role == "user" && Origin == "user_request";
        // The outline of the tool calls behind this assistant message (DreamSkillStage.Outline), in both stages' source.
        internal string? Tools { get; init; }
    }
    // A stage-1 item: what is worth remembering and the messages that establish it. Core adds provenance and authority.
    internal sealed record DreamNomination(string Content, IReadOnlyList<Guid> EvidenceMessageIds);
    internal sealed record DreamMessageBatch(
        IReadOnlyList<DreamMessage> Messages, bool HasMore);
    internal sealed record DreamPage(
        Guid Id, Guid ConversationId, int Stage, int StageItemCursor,
        // StageOneCompletedAt: when the memory review finished (set while the page waits for or takes the skill stage).
        int StageCharacterOffset, DateTime? StageOneCompletedAt,
        DateTime AvailableAt, IReadOnlyList<DreamMessage> Messages,
        // StageChunkTokens: the source-token budget a rejected range narrowed this stage to (DreamSizing), while the cursor
        // has not passed that range.
        int? StageChunkTokens = null);
    internal sealed record ConsolidationEmbeddingPage(
        Guid PageId, long Revision, string RoutingText);
    internal sealed record ConsolidationPage(
        MemoryWikiStore.WikiPage Page, byte[] ContentHash, byte[] NormalizedHash,
        string RoutingText, int ChunkOffset, Guid? ChunkKeepPageId,
        long? ChunkKeepRevision, long? ChunkSnapshotRevision);
    internal sealed record ConsolidationNeighborhood(
        ConsolidationPage Target, IReadOnlyList<ConsolidationPage> Candidates);
    internal sealed record MaintenanceStatus(
        bool Exists, long PageCount, long DreamBacklog,
        DateTime? LastDreamSuccessAt, DateTime? LastConsolidationSuccessAt,
        long PendingDreamPages, long DelayedDreamPages,
        // Open pages in the memory review (stage 1) and waiting for or in the skill review (stage 2).
        long StageOnePages, long StageTwoPages,
        long ActiveDreamTranscripts,
        IReadOnlyList<MaintenanceRunStatus> Runs,
        IReadOnlyList<DreamTranscriptStatus> Transcripts,
        ConsolidationStatus? Consolidation = null,
        long UnprocessableDreamMessages = 0,
        bool DreamHeldForCuration = false,
        bool TranscriptsTruncated = false,
        // Conversation-index sources that need explicit recovery (the memory index status lists them).
        long QuarantinedIndexSources = 0);
    internal sealed record MaintenanceRunStatus(
        string Kind, Guid? ConversationId, string Status, DateTime CutoffAt, int ProviderCalls,
        int ProcessedCount, int SkippedCount, int Attempts, DateTime AvailableAt,
        string? LastError, DateTime CreatedAt, DateTime UpdatedAt, DateTime? CompletedAt,
        long? TargetRevision, int TargetPageCount, int ProviderCallLimit,
        int DatabasePages, int CandidateCount, int AmbiguousCount, int ChunkCount,
        bool ConsolidationComplete, bool EmbeddingUnavailable);
    internal sealed record DreamTranscriptStatus(
        Guid ConversationId, string Title, long BacklogMessages, long OpenPages,
        long StageOnePages, long StageTwoPages,
        DateTime? NextEligibleAt, DateTime? LastDreamedAt, string? ActiveStatus,
        // Completed turns not yet on a Dream page, and when the first of them is old enough.
        long NewMessages = 0, DateTime? NewMessagesEligibleAt = null,
        // The conversation's latest Dream run and the scheduler's daily gates.
        string? LastRunStatus = null, string? LastRunError = null, DateTime? LastRunAt = null,
        DateTime? LastAssessmentAt = null, DateTime? LastFailureAt = null);
    internal sealed record ConsolidationStatus(
        long CurrentRevision, long LastConsolidatedRevision,
        DateTime? LastFullSweepAt, long DirtyIndexPages, long PendingReviewPages,
        long EmbeddedPages, long ActiveChunkPages, DateTime? OldestUnreviewedAt,
        long WikiChangesLastSevenDays, long PagesReviewedLastSevenDays);
}

internal sealed class DreamProjectionChangedException : Exception
{
}

internal sealed class ConsolidationProjectionChangedException : Exception
{
}
