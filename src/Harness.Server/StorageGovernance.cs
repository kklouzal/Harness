using Npgsql;

internal sealed record StorageGovernanceStatus(
    int MinimumAgeDays,
    DateTime EligibleBefore,
    long DatabaseBytes,
    long MessageCount,
    long MessageBytes,
    long AttachedFileCount,
    long AttachedFileBytes,
    long StagedFileCount,
    long StagedFileBytes,
    long EligibleStagedFileCount,
    long EligibleStagedFileBytes,
    long SemanticIndexCount,
    long SemanticIndexBytes,
    long EligibleSemanticIndexCount,
    long RetiredSemanticIndexCount,
    long WikiPageCount,
    long WikiBytes,
    long DreamBacklog,
    long ChannelPayloadCount,
    long ChannelPayloadBytes,
    long EligibleChannelPayloadCount,
    bool CanonicalHistoryAutomaticDeletion);

internal sealed class StorageGovernanceStore
{
    internal const int MinimumAgeDays = 120;
    internal const int CleanupBatchSize = 100;
    private readonly string _connectionString;
    private readonly WorkspaceSettings _workspaces;
    private readonly TimeProvider _timeProvider;

    internal StorageGovernanceStore(
        IConfiguration configuration,
        WorkspaceSettings workspaces,
        TimeProvider timeProvider)
        : this(configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException(
                "Required configuration 'ConnectionStrings:Postgres' is missing or empty."),
            workspaces, timeProvider)
    {
    }

    internal StorageGovernanceStore(
        string connectionString,
        WorkspaceSettings workspaces,
        TimeProvider timeProvider)
    {
        _connectionString = connectionString;
        _workspaces = workspaces;
        _timeProvider = timeProvider;
    }

    internal async Task<StorageGovernanceStatus> GetStatusAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT pg_database_size(current_database()),
              (SELECT count(*) FROM messages WHERE owner_user_id=@owner),
              (SELECT COALESCE(sum(octet_length(content)), 0) FROM messages WHERE owner_user_id=@owner),
              (SELECT count(*) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NOT NULL),
              (SELECT COALESCE(sum(byte_length), 0) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NOT NULL),
              (SELECT count(*) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NULL),
              (SELECT COALESCE(sum(byte_length), 0) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NULL),
              (SELECT count(*) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NULL AND created_at < @cutoff),
              (SELECT COALESCE(sum(byte_length), 0) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NULL AND created_at < @cutoff),
              (SELECT count(*) FROM agent_memories WHERE owner_user_id=@owner),
              (SELECT COALESCE(sum(pg_column_size(memory)), 0) FROM agent_memories memory WHERE owner_user_id=@owner),
              (SELECT count(*) FROM agent_memories memory
                 JOIN messages message ON message.id=memory.source_message_id
                 JOIN conversations conversation ON conversation.id=message.conversation_id
                 JOIN memory_dream_receipts receipt ON receipt.source_message_id=message.id
                    AND receipt.stage=3
                 JOIN memory_dream_pages dream_page ON dream_page.id=receipt.page_id
                WHERE memory.owner_user_id=@owner AND message.created_at < @cutoff
                  AND receipt.outcome='processed' AND receipt.content_hash=memory.content_hash
                  AND receipt.projection_version=@projection_version
                  AND dream_page.stage_three_completed_at IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM memory_write_candidates active_candidate
                    WHERE active_candidate.owner_user_id=@owner
                      AND active_candidate.agent_id=conversation.agent_id
                      AND active_candidate.origin='dream'
                      AND (active_candidate.dream_page_id=receipt.page_id
                        OR (active_candidate.dream_page_id IS NULL
                          AND active_candidate.evidence_message_ids @> ARRAY[message.id]))
                      AND active_candidate.status IN ('pending', 'processing'))
                  AND NOT EXISTS (SELECT 1 FROM memory_write_candidates candidate
                    WHERE candidate.owner_user_id=@owner AND candidate.agent_id=conversation.agent_id
                      AND candidate.origin='dream'
                      AND (candidate.dream_page_id=receipt.page_id
                        OR (candidate.dream_page_id IS NULL
                          AND candidate.evidence_message_ids @> ARRAY[message.id]))
                      AND candidate.status='failed')
                  AND EXISTS (SELECT 1 FROM memory_maintenance_runs consolidation
                    WHERE consolidation.owner_user_id=@owner
                      AND consolidation.agent_id=conversation.agent_id
                      AND consolidation.kind='consolidate' AND consolidation.status='succeeded'
                      AND consolidation.consolidation_complete
                      AND consolidation.target_revision IS NOT NULL
                      AND consolidation.skipped_count=0
                      AND consolidation.cursor_path IS NULL
                      AND NOT EXISTS (
                        SELECT 1 FROM agent_memory_wiki_pages newer_page
                        WHERE newer_page.owner_user_id=consolidation.owner_user_id
                          AND newer_page.agent_id=consolidation.agent_id
                          AND newer_page.revision > consolidation.target_revision)
                      AND consolidation.cutoff_at >= GREATEST(receipt.created_at, COALESCE((
                        SELECT max(candidate.updated_at) FROM memory_write_candidates candidate
                        WHERE candidate.owner_user_id=@owner AND candidate.agent_id=conversation.agent_id
                          AND candidate.origin='dream'
                          AND (candidate.dream_page_id=receipt.page_id
                            OR (candidate.dream_page_id IS NULL
                              AND candidate.evidence_message_ids @> ARRAY[message.id]))),
                        receipt.created_at),
                        COALESCE((SELECT max(page.updated_at) FROM agent_memory_wiki_pages page
                          WHERE page.owner_user_id=@owner
                            AND page.agent_id=conversation.agent_id), receipt.created_at)))),
              (SELECT count(*) FROM memory_index_retirements WHERE owner_user_id=@owner),
              (SELECT count(*) FROM agent_memory_wiki_pages WHERE owner_user_id=@owner),
              (SELECT COALESCE(sum(octet_length(markdown)), 0) FROM agent_memory_wiki_pages WHERE owner_user_id=@owner),
              (SELECT count(*) FROM messages message
                 JOIN conversations conversation ON conversation.id=message.conversation_id
                 LEFT JOIN runs run ON run.id=message.run_id
                WHERE message.owner_user_id=@owner
                  AND message.role IN ('user','assistant')
                  AND (message.run_id IS NULL
                    OR (run.completed_at IS NOT NULL AND (
                        (message.role='user' AND run.status IN (
                            'succeeded','failed','cancelled'))
                        OR (message.role='assistant' AND run.status='succeeded'))))
                  AND NOT EXISTS (SELECT 1 FROM memory_dream_receipts receipt
                    WHERE receipt.source_message_id=message.id AND receipt.stage=3
                      AND receipt.projection_version=@projection_version)),
              (SELECT count(*) FROM channel_inbound_events
                WHERE owner_user_id=@owner AND content IS NOT NULL),
              (SELECT COALESCE(sum(octet_length(content)), 0) FROM channel_inbound_events
                WHERE owner_user_id=@owner AND content IS NOT NULL),
              (SELECT count(*) FROM channel_inbound_events event
                WHERE event.owner_user_id=@owner AND event.content IS NOT NULL
                  AND event.created_at < @cutoff
                  AND event.activity_reaction_cleanup_required=FALSE
                  AND (event.status='ignored' OR (event.status='admitted'
                    AND event.run_id IS NOT NULL AND EXISTS (
                      SELECT 1 FROM messages message
                      WHERE message.run_id=event.run_id AND message.owner_user_id=@owner
                        AND message.role='user'))));
            """;
        var cutoff = Cutoff();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("cutoff", cutoff);
        command.Parameters.AddWithValue(
            "projection_version", AttachmentIndexProjection.Version);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Storage status returned no record.");
        return new StorageGovernanceStatus(
            MinimumAgeDays, cutoff,
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6),
            reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10),
            reader.GetInt64(11), reader.GetInt64(12), reader.GetInt64(13), reader.GetInt64(14),
            reader.GetInt64(15), reader.GetInt64(16), reader.GetInt64(17),
            reader.GetInt64(18), false);
    }

    internal async Task<int> RetireSemanticIndexesAsync(
        CancellationToken cancellationToken = default)
    {
        const string selectSql = """
            SELECT message.id, message.owner_user_id, conversation.agent_id, memory.memory_id
            FROM agent_memories memory
            JOIN messages message ON message.id=memory.source_message_id
            JOIN conversations conversation ON conversation.id=message.conversation_id
            JOIN memory_dream_receipts receipt ON receipt.source_message_id=message.id
                AND receipt.stage=3
            JOIN memory_dream_pages dream_page ON dream_page.id=receipt.page_id
            WHERE message.created_at < @cutoff
              AND receipt.outcome='processed'
              AND receipt.content_hash=memory.content_hash
              AND receipt.projection_version=@projection_version
              AND dream_page.stage_three_completed_at IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM memory_write_candidates active_candidate
                WHERE active_candidate.owner_user_id=message.owner_user_id
                  AND active_candidate.agent_id=conversation.agent_id
                  AND active_candidate.origin='dream'
                  AND (active_candidate.dream_page_id=receipt.page_id
                    OR (active_candidate.dream_page_id IS NULL
                      AND active_candidate.evidence_message_ids @> ARRAY[message.id]))
                  AND active_candidate.status IN ('pending', 'processing'))
              AND NOT EXISTS (SELECT 1 FROM memory_index_retirements retirement
                              WHERE retirement.source_message_id=message.id)
              AND NOT EXISTS (SELECT 1 FROM memory_write_candidates candidate
                WHERE candidate.owner_user_id=message.owner_user_id
                  AND candidate.agent_id=conversation.agent_id
                  AND candidate.origin='dream'
                  AND (candidate.dream_page_id=receipt.page_id
                    OR (candidate.dream_page_id IS NULL
                      AND candidate.evidence_message_ids @> ARRAY[message.id]))
                  AND candidate.status='failed')
              AND EXISTS (SELECT 1 FROM memory_maintenance_runs consolidation
                WHERE consolidation.owner_user_id=message.owner_user_id
                  AND consolidation.agent_id=conversation.agent_id
                  AND consolidation.kind='consolidate' AND consolidation.status='succeeded'
                  AND consolidation.consolidation_complete
                  AND consolidation.target_revision IS NOT NULL
                  AND consolidation.skipped_count=0
                  AND consolidation.cursor_path IS NULL
                  AND NOT EXISTS (
                    SELECT 1 FROM agent_memory_wiki_pages newer_page
                    WHERE newer_page.owner_user_id=consolidation.owner_user_id
                      AND newer_page.agent_id=consolidation.agent_id
                      AND newer_page.revision > consolidation.target_revision)
                  AND consolidation.cutoff_at >= GREATEST(receipt.created_at, COALESCE((
                    SELECT max(candidate.updated_at) FROM memory_write_candidates candidate
                    WHERE candidate.owner_user_id=message.owner_user_id
                      AND candidate.agent_id=conversation.agent_id
                      AND candidate.origin='dream'
                      AND (candidate.dream_page_id=receipt.page_id
                        OR (candidate.dream_page_id IS NULL
                          AND candidate.evidence_message_ids @> ARRAY[message.id]))),
                    receipt.created_at),
                    COALESCE((SELECT max(page.updated_at) FROM agent_memory_wiki_pages page
                      WHERE page.owner_user_id=message.owner_user_id
                        AND page.agent_id=conversation.agent_id), receipt.created_at)))
            ORDER BY message.created_at, message.id
            FOR UPDATE OF dream_page SKIP LOCKED
            LIMIT @limit;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var candidates = new List<(Guid MessageId, Guid OwnerUserId, Guid AgentId, Guid MemoryId)>();
        await using (var select = new NpgsqlCommand(selectSql, connection, transaction))
        {
            select.Parameters.AddWithValue("cutoff", Cutoff());
            select.Parameters.AddWithValue("limit", CleanupBatchSize);
            select.Parameters.AddWithValue(
                "projection_version", AttachmentIndexProjection.Version);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                candidates.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                    reader.GetGuid(3)));
        }
        foreach (var candidate in candidates)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO memory_index_retirements (
                    source_message_id, owner_user_id, agent_id, memory_id, reason)
                VALUES (@message, @owner, @agent, @memory, 'dreamed_and_consolidated')
                ON CONFLICT (source_message_id) DO NOTHING;
                DELETE FROM memory_index_jobs WHERE source_message_id=@message;
                DELETE FROM agent_memories WHERE source_message_id=@message;
                """, connection, transaction);
            command.Parameters.AddWithValue("message", candidate.MessageId);
            command.Parameters.AddWithValue("owner", candidate.OwnerUserId);
            command.Parameters.AddWithValue("agent", candidate.AgentId);
            command.Parameters.AddWithValue("memory", candidate.MemoryId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return candidates.Count;
    }

    internal async Task<int> RemoveAbandonedStagedFilesAsync(
        CancellationToken cancellationToken = default)
    {
        const string selectSql = """
            SELECT id, agent_id, workspace_relative_path
            FROM message_attachments
            WHERE message_id IS NULL AND created_at < @cutoff
            ORDER BY created_at, id
            FOR UPDATE SKIP LOCKED
            LIMIT @limit;
            """;
        var candidates = new List<(Guid Id, Guid AgentId, string RelativePath)>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(selectSql, connection, transaction))
        {
            command.Parameters.AddWithValue("cutoff", Cutoff());
            command.Parameters.AddWithValue("limit", CleanupBatchSize);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                candidates.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
        }
        var removed = 0;
        foreach (var item in candidates)
        {
            // Cross-filesystem/database atomicity is impossible. Removing the
            // exact managed copy first is retry-safe: a crash leaves the
            // canonical staged row, while an I/O failure keeps it discoverable.
            if (!AttachmentWorkspace.TryDeleteManagedCopy(
                    _workspaces, item.Id, item.AgentId, item.RelativePath)) continue;
            await using var delete = new NpgsqlCommand("""
                DELETE FROM message_attachments
                WHERE id=@id AND message_id IS NULL;
                """, connection, transaction);
            delete.Parameters.AddWithValue("id", item.Id);
            removed += await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    internal async Task<int> PruneDuplicateChannelPayloadsAsync(
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            WITH candidates AS (
                SELECT event.id
                FROM channel_inbound_events event
                WHERE event.content IS NOT NULL
                  AND event.created_at < @cutoff
                  AND event.activity_reaction_cleanup_required=FALSE
                  AND (event.status='ignored' OR (event.status='admitted'
                    AND event.run_id IS NOT NULL AND EXISTS (
                      SELECT 1 FROM messages message
                      WHERE message.run_id=event.run_id
                        AND message.owner_user_id=event.owner_user_id
                        AND message.role='user')))
                ORDER BY event.created_at, event.id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit
            )
            UPDATE channel_inbound_events event
            SET content=NULL, native_user_display_name=NULL, error=NULL,
                native_reply_message_id=NULL, native_reply_user_id=NULL,
                native_reply_occurred_at=NULL, native_reply_content=NULL,
                native_mentions='[]'::jsonb, native_attachments='[]'::jsonb,
                payload_pruned_at=clock_timestamp(), updated_at=clock_timestamp()
            FROM candidates
            WHERE event.id=candidates.id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        command.Parameters.AddWithValue("limit", CleanupBatchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<int> RemoveAppliedChannelTopologyEventsAsync(
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            DELETE FROM channel_topology_events event
            WHERE event.id IN (
                SELECT candidate.id
                FROM channel_topology_events candidate
                WHERE candidate.status='applied' AND candidate.created_at < @cutoff
                ORDER BY candidate.created_at, candidate.id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit);
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        command.Parameters.AddWithValue("limit", CleanupBatchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<int> RemoveTerminalChannelMessageMutationsAsync(
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            DELETE FROM channel_message_mutations mutation
            WHERE mutation.id IN (
                SELECT candidate.id
                FROM channel_message_mutations candidate
                WHERE candidate.status IN ('applied','ignored')
                  AND candidate.created_at < @cutoff
                ORDER BY candidate.created_at, candidate.id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit);
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        command.Parameters.AddWithValue("limit", CleanupBatchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private DateTime Cutoff() =>
        _timeProvider.GetUtcNow().UtcDateTime.AddDays(-MinimumAgeDays);

}

internal sealed class StorageGovernanceWorker(
    StorageGovernanceStore store,
    DatabaseInitializationReadiness readiness,
    ILogger<StorageGovernanceWorker> logger,
    SkillStore? skills = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var failed = false;
            try
            {
                async Task<int> RunClassAsync(
                    string name,
                    Func<CancellationToken, Task<int>> operation)
                {
                    try
                    {
                        return await operation(stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        failed = true;
                        logger.LogWarning(exception,
                            "Storage governance {MaintenanceClass} maintenance failed; it will be retried",
                            name);
                        return 0;
                    }
                }

                if (skills is not null) await RunClassAsync("skills", skills.RetireInactiveAsync);
                var retired = await RunClassAsync(
                    "semantic-index", store.RetireSemanticIndexesAsync);
                var staged = await RunClassAsync(
                    "staged-file", store.RemoveAbandonedStagedFilesAsync);
                var channel = await RunClassAsync(
                    "channel-payload", store.PruneDuplicateChannelPayloadsAsync);
                var topology = await RunClassAsync(
                    "channel-topology", store.RemoveAppliedChannelTopologyEventsAsync);
                var mutations = await RunClassAsync(
                    "channel-message-mutations",
                    store.RemoveTerminalChannelMessageMutationsAsync);
                if (retired > 0 || staged > 0 || channel > 0 || topology > 0
                    || mutations > 0)
                    logger.LogInformation(
                        "Storage governance retired {RetiredVectors} semantic indexes, removed {RemovedStagedFiles} abandoned staged files, pruned {PrunedChannelPayloads} duplicate channel payloads, removed {RemovedTopologyEvents} applied channel topology events, and removed {RemovedMessageMutations} terminal channel message mutations",
                        retired, staged, channel, topology, mutations);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                failed = true;
                logger.LogWarning(exception, "Storage governance pass failed; it will be retried");
            }
            await Task.Delay(failed ? FailureRetryInterval : Interval, stoppingToken);
        }
    }
}

internal static class StorageGovernanceEndpoints
{
    internal static void MapStorageGovernance(this WebApplication app) =>
        app.MapGet("/api/storage", async (
            StorageGovernanceStore store,
            CurrentIdentity identity,
            CancellationToken cancellationToken) =>
            Results.Ok(await store.GetStatusAsync(identity.User.Id, cancellationToken)));
}
