using Npgsql;

internal sealed record StorageGovernanceStatus(
    int MinimumAgeDays,
    DateTime EligibleBefore,
    // The whole database, every account: Administrators only (null for a User).
    long? DatabaseBytes,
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
    bool CanonicalHistoryAutomaticDeletion,
    long PendingManagedCopyRetirements,
    long BlockedManagedCopyRetirements,
    // The storage worker's last pass over every account: Administrators only (null for a User).
    StorageHousekeepingStatus? Housekeeping)
{
    /// <summary>
    /// What an account of this role may see. Every count but two is the account's own. The database size and the
    /// housekeeping pass (items removed and failed steps across all accounts) are instance-wide.
    /// </summary>
    internal StorageGovernanceStatus VisibleTo(string role) =>
        role == AccountRoles.Administrator ? this : this with { DatabaseBytes = null, Housekeeping = null };
}

/// <summary>
/// The storage worker's schedule and its last finished pass in this server process (all accounts; nothing is
/// stored). The Last* values and NextRunAt are null until the first pass after a start finishes. LastRemoved
/// counts the items that pass retired or removed; LastFailedSteps names the cleanup classes that failed in it.
/// </summary>
internal sealed record StorageHousekeepingStatus(
    int IntervalHours, DateTime? LastCompletedAt, long? LastRemoved, IReadOnlyList<string> LastFailedSteps, DateTime? NextRunAt);

internal sealed class StorageGovernanceStore
{
    internal const int MinimumAgeDays = 120;
    internal const int CleanupBatchSize = 100;
    // One predicate governs status and final locked retirement selection. Age
    // does not retire files still participating in active source/run work.
    // A memory vector whose message the memory review (Dreaming's stage 1) processed on its page and certified by a
    // complete consolidation after its last Dream candidate and Wiki change. Aliases: memory, message, conversation,
    // receipt (stage 1) and dream_page. The status count and the retirement selection use exactly this predicate.
    private const string RetirableSemanticIndexSql = """
        receipt.outcome='processed'
        AND receipt.content_hash=memory.content_hash
        AND receipt.projection_version=@projection_version
        -- A message the memory review recorded as unprocessable stays indexed (its receipt is not 'processed').
        AND dream_page.stage_one_completed_at IS NOT NULL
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
        """;

    private const string StagedEligibilitySql = """
        attachment.message_id IS NULL AND attachment.created_at<@cutoff
        AND attachment.workspace_relative_path IN (
            'inbox/'||attachment.id::text||'/'||attachment.original_file_name,
            'outbox/'||attachment.id::text||'/'||attachment.original_file_name,
            '.harness/inbox/'||attachment.id::text||'/'||attachment.original_file_name,
            '.harness/outbox/'||attachment.id::text||'/'||attachment.original_file_name)
        AND octet_length(attachment.original_file_name)<=240
        AND strpos(attachment.original_file_name,'/')=0 AND strpos(attachment.original_file_name,E'\\')=0
        AND attachment.original_file_name NOT IN ('.','..') AND attachment.original_file_name !~ '[[:cntrl:]]'
        AND NOT EXISTS(SELECT 1 FROM runs active_run WHERE active_run.conversation_id=attachment.conversation_id
            AND active_run.status IN ('queued','running'))
        AND NOT EXISTS(SELECT 1 FROM tool_executions active_tool WHERE active_tool.id=attachment.source_tool_execution_id
            AND active_tool.status IN ('pending','running'))
        AND NOT EXISTS(SELECT 1 FROM channel_inbound_events active_source WHERE active_source.id=attachment.source_channel_event_id
            AND active_source.status IN ('received','processing'))
        AND NOT EXISTS(SELECT 1 FROM managed_attachment_retirements retirement WHERE retirement.attachment_id=attachment.id)
        """;
    private readonly string _connectionString;
    private readonly ExecutionRootResolver _executionRoots;
    private readonly TimeProvider _timeProvider;
    private StorageHousekeepingStatus _housekeeping = new(StorageGovernanceWorker.IntervalHours, null, null, [], null);

    /// <summary>The worker reports each finished pass and the delay it will now wait.</summary>
    internal void RecordHousekeepingPass(long removed, IReadOnlyList<string> failedSteps, TimeSpan nextDelay)
    {
        var completed = _timeProvider.GetUtcNow().UtcDateTime;
        Volatile.Write(ref _housekeeping, new StorageHousekeepingStatus(
            StorageGovernanceWorker.IntervalHours, completed, removed, [.. failedSteps], completed + nextDelay));
    }

    internal StorageGovernanceStore(
        IConfiguration configuration,
        ExecutionRootResolver executionRoots,
        TimeProvider timeProvider)
        : this(configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException(
                "Required configuration 'ConnectionStrings:Postgres' is missing or empty."),
            executionRoots, timeProvider)
    {
    }

    internal StorageGovernanceStore(
        string connectionString,
        ExecutionRootResolver executionRoots,
        TimeProvider timeProvider)
    {
        _connectionString = connectionString;
        _executionRoots = executionRoots;
        _timeProvider = timeProvider;
    }

    internal async Task<StorageGovernanceStatus> GetStatusAsync(
        Guid ownerUserId,
        CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT pg_database_size(current_database()),
              stored.count, stored.bytes,
              (SELECT count(*) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NOT NULL),
              (SELECT COALESCE(sum(byte_length), 0) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NOT NULL AND content_of IS NULL),
              (SELECT count(*) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NULL),
              (SELECT COALESCE(sum(byte_length), 0) FROM message_attachments WHERE owner_user_id=@owner AND message_id IS NULL AND content_of IS NULL),
              (SELECT count(*) FROM message_attachments attachment WHERE owner_user_id=@owner AND {StagedEligibilitySql}),
              (SELECT COALESCE(sum(byte_length), 0) FROM message_attachments attachment WHERE owner_user_id=@owner AND {StagedEligibilitySql}),
              indexed.count, indexed.bytes,
              (SELECT count(*) FROM agent_memories memory
                 JOIN messages message ON message.id=memory.source_message_id
                 JOIN conversations conversation ON conversation.id=message.conversation_id
                 JOIN memory_dream_receipts receipt ON receipt.source_message_id=message.id
                    AND receipt.stage=1
                 JOIN memory_dream_pages dream_page ON dream_page.id=receipt.page_id
                WHERE memory.owner_user_id=@owner AND message.created_at < @cutoff
                  AND {RetirableSemanticIndexSql}),
              (SELECT count(*) FROM memory_index_retirements WHERE owner_user_id=@owner),
              (SELECT count(*) FROM agent_memory_wiki_pages WHERE owner_user_id=@owner),
              (SELECT COALESCE(sum(octet_length(markdown)), 0) FROM agent_memory_wiki_pages WHERE owner_user_id=@owner),
              (SELECT count(*) FROM messages message
                 JOIN conversations conversation ON conversation.id=message.conversation_id
                 LEFT JOIN runs run ON run.id=message.run_id
                WHERE message.owner_user_id=@owner
                  AND message.role IN ('user','assistant')
                  AND {TranscriptVisibility.MessageSql("message")}
                  AND {MemoryMaintenanceStore.DreamMessageEligibleSql("message", "run", "'infinity'::timestamptz")}
                  AND NOT EXISTS (SELECT 1 FROM memory_dream_receipts receipt
                    WHERE receipt.source_message_id=message.id AND receipt.stage=1
                      AND receipt.projection_version=@projection_version)),
              payloads.count, payloads.bytes,
              (SELECT count(*) FROM channel_inbound_events event
                WHERE event.owner_user_id=@owner AND event.content IS NOT NULL
                  AND event.created_at < @cutoff
                  AND event.activity_reaction_cleanup_required=FALSE
                  AND (event.status='ignored' OR (event.status='admitted'
                    AND event.run_id IS NOT NULL AND EXISTS (
                      SELECT 1 FROM messages message
                      WHERE message.run_id=event.run_id AND message.owner_user_id=@owner
                        AND message.role='user'))
                    OR {SteeredCopySql})),
              (SELECT count(*) FROM managed_attachment_retirements WHERE owner_user_id=@owner AND completed_at IS NULL),
              (SELECT count(*) FROM managed_attachment_retirements WHERE owner_user_id=@owner
                AND completed_at IS NULL AND (automatic_attempts>=8 OR last_error_code IN ('copy_changed','copy_not_regular','active_attachment','capture_unconfirmed')))
            -- The three large tables are read once each, for their count and their bytes together.
            FROM (SELECT count(*) AS count, COALESCE(sum(octet_length(content)), 0) AS bytes FROM messages WHERE owner_user_id=@owner) stored
            CROSS JOIN (
                -- The size of the columns that vary, as stored, and about 128 bytes for the rest. The size of the whole row would
                -- first read every vector back in.
                SELECT count(*) AS count, COALESCE(sum(128 + pg_column_size(content) + pg_column_size(embedding)
                    + COALESCE(pg_column_size(search_vector), 0) + COALESCE(pg_column_size(content_hash), 0)
                    + pg_column_size(embedding_provider) + pg_column_size(embedding_model)
                    + COALESCE(pg_column_size(embedding_provider_fingerprint), 0)), 0) AS bytes
                FROM agent_memories WHERE owner_user_id=@owner) indexed
            CROSS JOIN (
                SELECT count(*) AS count, COALESCE(sum(octet_length(content) + COALESCE(octet_length(content_markup), 0)), 0) AS bytes
                FROM channel_inbound_events WHERE owner_user_id=@owner AND content IS NOT NULL) payloads;
            """;
        var cutoff = Cutoff();
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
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
            reader.GetInt64(18), false, reader.GetInt64(19), reader.GetInt64(20), Volatile.Read(ref _housekeeping));
    }

    private readonly OwnerRotation _rotation = new();

    // Retention visits every account in any state (spec 8.3), one owner's bounded work at a time. The
    // rotation passes over an owner whose cleanup failed, so a retry reaches the others first.
    private async Task<int> ForEachOwnerAsync(
        Func<Guid, CancellationToken, Task<int>> operation, CancellationToken cancellationToken) =>
        await VisitAsync(await AccountDirectory.AllOwnersAsync(_connectionString, cancellationToken), operation, cancellationToken);

    private async Task<int> VisitAsync(
        IReadOnlyList<Guid> owners, Func<Guid, CancellationToken, Task<int>> operation, CancellationToken cancellationToken)
    {
        var total = 0;
        foreach (var owner in _rotation.Order(owners))
        {
            _rotation.Served(owner);
            total += await operation(owner, cancellationToken);
        }
        return total;
    }

    internal Task<int> RetireSemanticIndexesAsync(CancellationToken cancellationToken = default) =>
        ForEachOwnerAsync(RetireSemanticIndexesAsync, cancellationToken);

    private async Task<int> RetireSemanticIndexesAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string selectSql = $"""
            SELECT message.id, message.owner_user_id, conversation.agent_id, memory.memory_id
            FROM agent_memories memory
            JOIN messages message ON message.id=memory.source_message_id
            JOIN conversations conversation ON conversation.id=message.conversation_id
            JOIN agents agent ON agent.id=conversation.agent_id
                AND agent.owner_user_id=conversation.owner_user_id
            JOIN users owner ON owner.id=message.owner_user_id
            JOIN memory_dream_receipts receipt ON receipt.source_message_id=message.id
                AND receipt.stage=1
            JOIN memory_dream_pages dream_page ON dream_page.id=receipt.page_id
            WHERE message.owner_user_id=@owner_user_id AND message.created_at < @cutoff
              AND {RetirableSemanticIndexSql}
            ORDER BY message.created_at, message.id
            FOR UPDATE OF dream_page SKIP LOCKED
            FOR KEY SHARE OF message, conversation, agent, owner SKIP LOCKED
            LIMIT @limit;
            """;
        // Deleters lock user/agent/conversation, then each message, whose BEFORE DELETE
        // trigger deletes its dream page. This selection takes every row lock the writes
        // below would otherwise wait on (the retirement FKs' key shares) together with the
        // page, without waiting: a source already being deleted is skipped, and a deleter
        // arriving later waits for this short transaction instead of forming a cycle with it.
        // The index job and vector rows keep the publication order (job, then cache).
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var candidates = new List<(Guid MessageId, Guid OwnerUserId, Guid AgentId, Guid MemoryId)>();
        await using (var select = new NpgsqlCommand(selectSql, connection, transaction))
        {
            select.Parameters.AddWithValue("owner_user_id", ownerUserId);
            select.Parameters.AddWithValue("cutoff", Cutoff());
            select.Parameters.AddWithValue("limit", CleanupBatchSize);
            select.Parameters.AddWithValue(
                "projection_version", AttachmentIndexProjection.Version);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                candidates.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                    reader.GetGuid(3)));
        }
        // The whole batch in one round trip, in the same transaction and order: every receipt, then the index jobs,
        // then the vectors. Any failure still rolls back every candidate, as a failure of one did when each was sent alone.
        if (candidates.Count > 0)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO memory_index_retirements (
                    source_message_id, owner_user_id, agent_id, memory_id, reason)
                SELECT item.message, item.owner, item.agent, item.memory, 'dreamed_and_consolidated'
                FROM unnest(@messages::uuid[], @owners::uuid[], @agents::uuid[], @memories::uuid[])
                    AS item(message, owner, agent, memory)
                ON CONFLICT (source_message_id) DO NOTHING;
                DELETE FROM memory_index_jobs WHERE source_message_id=ANY(@messages);
                DELETE FROM agent_memories WHERE source_message_id=ANY(@messages);
                """, connection, transaction);
            command.Parameters.AddWithValue("messages", candidates.Select(candidate => candidate.MessageId).ToArray());
            command.Parameters.AddWithValue("owners", candidates.Select(candidate => candidate.OwnerUserId).ToArray());
            command.Parameters.AddWithValue("agents", candidates.Select(candidate => candidate.AgentId).ToArray());
            command.Parameters.AddWithValue("memories", candidates.Select(candidate => candidate.MemoryId).ToArray());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return candidates.Count;
    }

    internal async Task<int> RemoveAbandonedStagedFilesAsync(
        CancellationToken cancellationToken = default)
    {
        var failures = new List<Exception>();
        var completed = await VisitAsync(await RetirementOwnersAsync(cancellationToken),
            (owner, token) => RemoveAbandonedStagedFilesAsync(owner, failures, token), cancellationToken);
        if (failures.Count > 0)
            throw new AggregateException("Staged sources were durably retired, but bounded physical cleanup has pending copies.", failures);
        return completed;
    }

    // Retirement journal rows have no account foreign key and outlive a deleted account (spec 8.3), so
    // this cleanup also visits every owner they name. The read projects only owner ids.
    private async Task<IReadOnlyList<Guid>> RetirementOwnersAsync(CancellationToken cancellationToken)
    {
        var owners = new HashSet<Guid>(await AccountDirectory.AllOwnersAsync(_connectionString, cancellationToken));
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var journal = new NpgsqlCommand("SELECT harness_retirement_journal_owners()", connection);
        await using var reader = await journal.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) owners.Add(reader.GetGuid(0));
        return [.. owners.Order()];
    }

    private async Task<int> RemoveAbandonedStagedFilesAsync(
        Guid ownerUserId, List<Exception> failures, CancellationToken cancellationToken)
    {
        var failuresBefore = failures.Count;
        var pending = new List<ManagedAttachmentRetirement>();
        var completed = 0;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
        await using (var due = new NpgsqlCommand($"""
            SELECT {ManagedAttachmentRetirements.ReceiptColumns} FROM managed_attachment_retirements
            WHERE owner_user_id=@owner AND completed_at IS NULL AND available_at<=clock_timestamp() AND automatic_attempts<8
                AND (last_error_code IS NULL OR last_error_code NOT IN ('copy_changed','copy_not_regular','active_attachment','capture_unconfirmed'))
            ORDER BY available_at,created_at,attachment_id LIMIT @limit;
            """, ownerDb.Connection))
        {
            due.Parameters.AddWithValue("owner", ownerUserId);
            due.Parameters.AddWithValue("limit", CleanupBatchSize);
            await using var reader = await due.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                pending.Add(ManagedAttachmentRetirement.ReadReceipt(reader));
        }
        foreach (var copy in pending)
        {
            try
            {
                if (await ManagedAttachmentRetirements.CleanupAsync(_connectionString, _executionRoots, copy,
                        explicitReconciliation: false, cancellationToken)) completed++;
            }
            catch (AttachmentRetirementCleanupException failure) { failures.Add(failure); }
        }
        // A file that a branch shares with its original has no copy of its own to clean up (AttachmentStaging.RetireAsync).
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
        await using (var shared = new NpgsqlCommand($"""
            DELETE FROM message_attachments attachment WHERE attachment.owner_user_id=@owner AND attachment.message_id IS NULL
                AND attachment.created_at<@cutoff AND NOT {ManagedAttachmentRetirements.OwnFileSql("attachment")}
                AND NOT EXISTS(SELECT 1 FROM run_steering_requests held WHERE held.conversation_id=attachment.conversation_id
                    AND held.delivery_status='pending' AND attachment.id=ANY(held.attachment_ids));
            """, ownerDb.Connection))
        {
            shared.Parameters.AddWithValue("owner", ownerUserId);
            shared.Parameters.AddWithValue("cutoff", Cutoff());
            completed += await shared.ExecuteNonQueryAsync(cancellationToken);
        }
        var candidates = new List<ManagedAttachmentRetirement>();
        var current = new List<ManagedAttachmentRetirement>();
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken))
        {
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            await using (var select = new NpgsqlCommand($"""
            SELECT {ManagedAttachmentRetirements.Columns} FROM message_attachments attachment
            WHERE attachment.owner_user_id=@owner AND {StagedEligibilitySql} ORDER BY created_at,id LIMIT @limit;
            """, connection, transaction))
            {
                select.Parameters.AddWithValue("owner", ownerUserId);
                select.Parameters.AddWithValue("cutoff", Cutoff());
                select.Parameters.AddWithValue("limit", CleanupBatchSize - pending.Count);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) candidates.Add(ManagedAttachmentRetirement.Read(reader));
            }
            if (candidates.Count > 0)
            {
                await ManagedAttachmentRetirements.LockOwnerAsync(connection, transaction, ownerUserId, cancellationToken);
                await using (var locked = new NpgsqlCommand($"""
                SELECT {ManagedAttachmentRetirements.Columns} FROM message_attachments attachment
                WHERE attachment.owner_user_id=@owner AND id=ANY(@ids) AND {StagedEligibilitySql} ORDER BY created_at,id FOR UPDATE SKIP LOCKED;
                """, connection, transaction))
                {
                    locked.Parameters.AddWithValue("owner", ownerUserId);
                    locked.Parameters.AddWithValue("ids", candidates.Select(copy => copy.Id).ToArray());
                    locked.Parameters.AddWithValue("cutoff", Cutoff());
                    await using var reader = await locked.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken)) current.Add(ManagedAttachmentRetirement.Read(reader));
                }
                foreach (var copy in current)
                    await ManagedAttachmentRetirements.RecordAsync(connection, transaction, copy, "abandoned", cancellationToken);
                await ManagedAttachmentRetirements.CommitAsync(connection, transaction, _connectionString, current, cancellationToken);
            }
        }
        foreach (var copy in current)
        {
            try
            {
                if (await ManagedAttachmentRetirements.CleanupAsync(_connectionString, _executionRoots, copy,
                        explicitReconciliation: false, cancellationToken)) completed++;
            }
            catch (AttachmentRetirementCleanupException failure) { failures.Add(failure); }
        }
        if (failures.Count > failuresBefore) return completed;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
        await using (var prune = new NpgsqlCommand("""
            WITH expired AS (SELECT attachment_id FROM managed_attachment_retirements
                WHERE owner_user_id=@owner AND completed_at<@cutoff ORDER BY completed_at,attachment_id FOR UPDATE SKIP LOCKED LIMIT @limit)
            DELETE FROM managed_attachment_retirements retirement USING expired
                WHERE retirement.attachment_id=expired.attachment_id;
            """, ownerDb.Connection))
        {
            prune.Parameters.AddWithValue("owner", ownerUserId);
            prune.Parameters.AddWithValue("cutoff", Cutoff());
            prune.Parameters.AddWithValue("limit", CleanupBatchSize);
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }
        return completed;
    }

    // A text-channel message delivered as steering is kept in its run's input
    // message (RunSteeringStore), under its own receipt; the inbox copy is a duplicate.
    private const string SteeredCopySql = """
        (event.status='admitted' AND event.disposition='steered_at_boundary' AND EXISTS (
            SELECT 1 FROM messages message
            JOIN conversation_input_appends appended ON appended.message_id=message.id
            WHERE message.conversation_id=event.conversation_id
              AND message.owner_user_id=event.owner_user_id AND message.role='user'
              AND appended.origin='user_steering'
              AND appended.receipt='channel:' || replace(event.id::text, '-', '') || ':' || event.turn_revision))
        """;

    internal Task<int> PruneDuplicateChannelPayloadsAsync(CancellationToken cancellationToken = default) =>
        ForEachOwnerAsync((owner, token) => RepeatBatchesAsync(
            batchToken => PruneDuplicateChannelPayloadsAsync(owner, batchToken), token), cancellationToken);

    private async Task<int> PruneDuplicateChannelPayloadsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH candidates AS (
                SELECT event.id
                FROM channel_inbound_events event
                WHERE event.owner_user_id=@owner AND event.content IS NOT NULL
                  AND event.created_at < @cutoff
                  AND event.activity_reaction_cleanup_required=FALSE
                  AND (event.status='ignored' OR (event.status='admitted'
                    AND event.run_id IS NOT NULL AND EXISTS (
                      SELECT 1 FROM messages message
                      WHERE message.run_id=event.run_id
                        AND message.owner_user_id=event.owner_user_id
                        AND message.role='user'))
                    OR {SteeredCopySql})
                ORDER BY event.created_at, event.id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit
            )
            , pruned AS (
            UPDATE channel_inbound_events event
            SET content=NULL, native_user_display_name=NULL, native_user_name=NULL, sender_label=NULL, error=NULL,
                native_reply_message_id=NULL, native_reply_user_id=NULL,
                native_reply_occurred_at=NULL, native_reply_content=NULL,
                native_reply_user_display_name=NULL, native_reply_user_name=NULL, reply_label=NULL,
                native_mentions='[]'::jsonb, native_attachments='[]'::jsonb,
                voice_others_speaking=NULL, voice_speech_milliseconds=NULL, voice_unstarted_outbox_id=NULL,
                payload_pruned_at=clock_timestamp(), updated_at=clock_timestamp()
            FROM candidates
            WHERE event.id=candidates.id
            RETURNING event.id
            )
            -- Clearing content advances the source revision and retires its Sidechat score in the same statement.
            SELECT count(*)::integer FROM pruned;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        command.Parameters.AddWithValue("limit", CleanupBatchSize);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal Task<int> RemoveAppliedChannelTopologyEventsAsync(CancellationToken cancellationToken = default) =>
        RepeatBatchesAsync(RemoveAppliedChannelTopologyBatchAsync, cancellationToken);

    private async Task<int> RemoveAppliedChannelTopologyBatchAsync(CancellationToken cancellationToken)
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
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        command.Parameters.AddWithValue("limit", CleanupBatchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Global channel receipts past retention. Both ages exceed the adapter replay horizon, past which admission
    /// refuses an event outright, so a receipt is never gone while its event could still be taken as new. An
    /// admitted receipt lasts as long as other channel history; a rejected one needs only the shorter age.
    /// Closed-route tombstones are diagnostics of the admitted age (MinimumAgeDays), removed through a definer
    /// that fixes that age, since the serving role cannot delete them. No row lock: receipts are immutable and
    /// the serving role has no UPDATE on them, which FOR UPDATE would need; a row another pass deleted first is
    /// simply not counted.
    /// </summary>
    internal Task<int> RemoveExpiredChannelReceiptsAsync(CancellationToken cancellationToken = default) =>
        RepeatBatchesAsync(RemoveExpiredChannelReceiptBatchAsync, cancellationToken);

    private async Task<int> RemoveExpiredChannelReceiptBatchAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            WITH removed AS (
                DELETE FROM channel_event_receipts receipt
                WHERE receipt.id IN (
                    SELECT candidate.id FROM channel_event_receipts candidate
                    WHERE candidate.created_at < @rejected_cutoff
                      AND (candidate.disposition <> 'admitted' OR candidate.created_at < @cutoff)
                    ORDER BY candidate.created_at, candidate.id
                    LIMIT @limit)
                RETURNING 1
            )
            SELECT (SELECT count(*) FROM removed) + harness_prune_channel_route_tombstones(@limit);
            """;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        command.Parameters.AddWithValue("rejected_cutoff", _timeProvider.GetUtcNow().UtcDateTime - ChannelEventRetention.RejectedReceiptRetention);
        command.Parameters.AddWithValue("limit", CleanupBatchSize);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    internal Task<int> RemoveTerminalChannelMessageMutationsAsync(CancellationToken cancellationToken = default) =>
        ForEachOwnerAsync((owner, token) => RepeatBatchesAsync(
            batchToken => RemoveTerminalChannelMessageMutationsAsync(owner, batchToken), token), cancellationToken);

    private async Task<int> RemoveTerminalChannelMessageMutationsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string sql = """
            DELETE FROM channel_message_mutations mutation
            WHERE mutation.id IN (
                SELECT candidate.id
                FROM channel_message_mutations candidate
                WHERE candidate.owner_user_id=@owner AND candidate.status IN ('applied','ignored')
                  AND candidate.created_at < @cutoff
                ORDER BY candidate.created_at, candidate.id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit);
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("cutoff", Cutoff());
        command.Parameters.AddWithValue("limit", CleanupBatchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal const int MaintenanceRunRetentionDays = 30;
    internal const int MaxMaintenanceRunBatchesPerPass = 20;
    internal const int HeartbeatBatchSize = 25;
    internal const int MaxHeartbeatBatchesPerPass = 20;
    internal const int MaxCleanupBatchesPerPass = 20;

    // A class whose inflow can exceed one batch per pass (a busy channel adds receipts and topology events for
    // every event) repeats committed batches until one comes back short, at most MaxCleanupBatchesPerPass. One
    // batch per six-hour pass removed at most 400 rows a day, so a larger inflow left a backlog that only grew.
    private static async Task<int> RepeatBatchesAsync(Func<CancellationToken, Task<int>> batch, CancellationToken cancellationToken)
    {
        var removed = 0;
        for (var pass = 0; pass < MaxCleanupBatchesPerPass; pass++)
        {
            var count = await batch(cancellationToken);
            removed += count;
            if (count < CleanupBatchSize) break;
        }
        return removed;
    }

    // Terminal memory-maintenance runs older than the retention window, in bounded batches. Kept:
    // every pending or processing run; runs Dream receipts (FK, ON DELETE CASCADE: the receipts are
    // the Dream evidence) or write candidates (their cleanup provenance) reference (Dream attempt records
    // cascade with their run: DreamSelfTuning reads 7 days of them, well inside this 30-day window); and per
    // (owner, agent, kind, conversation) the newest terminal and the newest succeeded run, which
    // continuation, scheduling and status read; per agent the newest consolidation that can
    // certify semantic retirement (RetireSemanticIndexesAsync). Older terminal runs only feed
    // gates of at most one day, which treat them like no run at all.
    internal Task<int> RemoveTerminalMaintenanceRunsAsync(CancellationToken cancellationToken = default) =>
        ForEachOwnerAsync(RemoveTerminalMaintenanceRunsAsync, cancellationToken);

    private async Task<int> RemoveTerminalMaintenanceRunsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string sql = """
            DELETE FROM memory_maintenance_runs run
            WHERE run.id IN (
                SELECT candidate.id
                FROM memory_maintenance_runs candidate
                WHERE candidate.owner_user_id=@owner AND candidate.status IN ('succeeded','failed') AND candidate.completed_at < @cutoff
                  AND NOT EXISTS (SELECT 1 FROM memory_dream_receipts receipt
                      WHERE receipt.maintenance_run_id=candidate.id)
                  AND NOT EXISTS (SELECT 1 FROM memory_write_candidates edit
                      WHERE edit.dream_maintenance_run_id=candidate.id)
                  AND EXISTS (SELECT 1 FROM memory_maintenance_runs newer
                      WHERE newer.owner_user_id=candidate.owner_user_id AND newer.agent_id=candidate.agent_id
                        AND newer.kind=candidate.kind
                        AND newer.conversation_id IS NOT DISTINCT FROM candidate.conversation_id
                        AND newer.status IN ('succeeded','failed')
                        AND (newer.created_at, newer.id) > (candidate.created_at, candidate.id))
                  AND (candidate.status<>'succeeded' OR EXISTS (SELECT 1 FROM memory_maintenance_runs newer
                      WHERE newer.owner_user_id=candidate.owner_user_id AND newer.agent_id=candidate.agent_id
                        AND newer.kind=candidate.kind
                        AND newer.conversation_id IS NOT DISTINCT FROM candidate.conversation_id
                        AND newer.status='succeeded'
                        AND (newer.created_at, newer.id) > (candidate.created_at, candidate.id)))
                  AND NOT (candidate.kind='consolidate' AND candidate.status='succeeded'
                      AND candidate.consolidation_complete AND candidate.target_revision IS NOT NULL
                      AND candidate.skipped_count=0
                      AND NOT EXISTS (SELECT 1 FROM memory_maintenance_runs newer
                          WHERE newer.owner_user_id=candidate.owner_user_id AND newer.agent_id=candidate.agent_id
                            AND newer.kind='consolidate' AND newer.status='succeeded'
                            AND newer.consolidation_complete AND newer.target_revision IS NOT NULL
                            AND newer.skipped_count=0
                            AND (newer.created_at, newer.id) > (candidate.created_at, candidate.id)))
                ORDER BY candidate.completed_at, candidate.id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit);
            """;
        var removed = 0;
        for (var batch = 0; batch < MaxMaintenanceRunBatchesPerPass; batch++)
        {
            // Each batch commits by itself, so its row locks end with the batch.
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("cutoff",
                _timeProvider.GetUtcNow().UtcDateTime.AddDays(-MaintenanceRunRetentionDays));
            command.Parameters.AddWithValue("limit", CleanupBatchSize);
            var count = await command.ExecuteNonQueryAsync(cancellationToken);
            removed += count;
            if (count < CleanupBatchSize) break;
        }
        return removed;
    }

    // Heartbeat beats older than 30 days (AgentHeartbeat.RunRetentionDays), a few at a time: one beat can hold a long transcript.
    internal Task<int> RemoveOldHeartbeatsAsync(CancellationToken cancellationToken = default) =>
        ForEachOwnerAsync(async (owner, token) =>
        {
            var cutoff = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-AgentHeartbeat.RunRetentionDays);
            var removed = 0;
            for (var batch = 0; batch < MaxHeartbeatBatchesPerPass; batch++)
            {
                var count = await HeartbeatStore.RemoveOldBeatsAsync(_connectionString, owner, cutoff, HeartbeatBatchSize, token);
                removed += count;
                if (count < HeartbeatBatchSize) break;
            }
            return removed;
        }, cancellationToken);

    // Wiki page history past its retention (MemoryWikiHistory: 30 days, 7 after a withdrawal mark), in committed batches.
    internal Task<int> RemoveExpiredWikiHistoryAsync(CancellationToken cancellationToken = default) =>
        ForEachOwnerAsync((owner, token) => RepeatBatchesAsync(batchToken => RemoveExpiredWikiHistoryBatchAsync(owner, batchToken), token),
            cancellationToken);

    private async Task<int> RemoveExpiredWikiHistoryBatchAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(MemoryWikiHistory.PruneSql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("cutoff", now.AddDays(-MemoryWikiHistory.RetentionDays));
        command.Parameters.AddWithValue("withdrawn_cutoff", now.AddDays(-MemoryWikiHistory.WithdrawnRetentionDays));
        command.Parameters.AddWithValue("limit", CleanupBatchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Per-call usage rows past their retention (docs/usage.md); the hourly summaries they were folded into stay.</summary>
    internal Task<int> RemoveExpiredProviderCallsAsync(CancellationToken cancellationToken = default) =>
        ForEachOwnerAsync((owner, token) => RepeatBatchesAsync(batchToken => RemoveExpiredProviderCallsBatchAsync(owner, batchToken), token),
            cancellationToken);

    private async Task<int> RemoveExpiredProviderCallsBatchAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            DELETE FROM provider_calls WHERE id IN (
                SELECT id FROM provider_calls WHERE owner_user_id=@owner AND completed_at < @cutoff
                ORDER BY completed_at, id LIMIT @limit)
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("cutoff", _timeProvider.GetUtcNow().UtcDateTime.AddDays(-ProviderCallContract.RawRetentionDays));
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
    SavedOutputRetention savedOutputs,
    SkillStore? skills = null,
    SkillMatchPass? skillMatches = null,
    SkillCurationQueue? skillCuration = null) : BackgroundService
{
    internal const int IntervalHours = 6;
    private static readonly TimeSpan Interval = TimeSpan.FromHours(IntervalHours);
    private static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var failed = false;
            var failedSteps = new List<string>();
            long removed = 0;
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
                        failedSteps.Add(name);
                        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception,
                            "Storage governance {MaintenanceClass} maintenance failed; it will be retried",
                            name);
                        return 0;
                    }
                }

                var inactiveSkills = skills is null ? 0 : await RunClassAsync("skills", skills.RetireInactiveAsync);
                // The post-run skill match pass: outcomes, misses, recurrences, promotion and demotion (no model call).
                if (skillMatches is not null) await RunClassAsync("skill-matches", skillMatches.RunAsync);
                // The model work the pass found (usage reviews, recurrence and duplicate confirmations), queued for skill learning.
                if (skillCuration is not null) await RunClassAsync("skill-curation", skillCuration.RunAsync);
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
                var receipts = await RunClassAsync(
                    "channel-receipts", store.RemoveExpiredChannelReceiptsAsync);
                var maintenanceRuns = await RunClassAsync(
                    "memory-maintenance-runs", store.RemoveTerminalMaintenanceRunsAsync);
                var wikiHistory = await RunClassAsync("wiki-history", store.RemoveExpiredWikiHistoryAsync);
                var heartbeats = await RunClassAsync("heartbeats", store.RemoveOldHeartbeatsAsync);
                var providerCalls = await RunClassAsync("provider-calls", store.RemoveExpiredProviderCallsAsync);
                var outputs = await RunClassAsync("saved-outputs", savedOutputs.RunAsync);
                removed = (long)inactiveSkills + retired + staged + channel + topology + mutations + receipts + maintenanceRuns + wikiHistory
                    + heartbeats + providerCalls + outputs;
                if (retired > 0 || staged > 0 || channel > 0 || topology > 0
                    || mutations > 0 || receipts > 0 || maintenanceRuns > 0 || wikiHistory > 0 || heartbeats > 0 || providerCalls > 0 || outputs > 0)
                    if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation(
                        "Storage governance retired {RetiredVectors} semantic indexes, removed {RemovedStagedFiles} abandoned staged files, pruned {PrunedChannelPayloads} duplicate channel payloads, removed {RemovedTopologyEvents} applied channel topology events, removed {RemovedMessageMutations} terminal channel message mutations, removed {RemovedChannelReceipts} expired channel receipts, removed {RemovedMaintenanceRuns} terminal memory maintenance runs, removed {RemovedWikiHistory} expired Wiki page versions, removed {RemovedHeartbeats} old heartbeats, removed {RemovedProviderCalls} expired usage call records, and removed the saved output of {RemovedOutputs} commands and MCP calls",
                        retired, staged, channel, topology, mutations, receipts, maintenanceRuns, wikiHistory, heartbeats, providerCalls, outputs);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                failed = true;
                failedSteps.Add("pass");
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Storage governance pass failed; it will be retried");
            }
            var delay = failed ? FailureRetryInterval : Interval;
            store.RecordHousekeepingPass(removed, failedSteps, delay);
            await Task.Delay(delay, stoppingToken);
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
            Results.Ok((await store.GetStatusAsync(identity.User.Id, cancellationToken)).VisibleTo(identity.User.Role)));
}
