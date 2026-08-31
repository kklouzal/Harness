using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

internal sealed class MemoryMaintenanceStore
{
    internal const int MaxProviderCallsPerCycle = 6;
    internal const int MaxAttempts = 5;
    internal static readonly TimeSpan CycleInterval = TimeSpan.FromDays(1);
    private readonly string _connectionString;

    internal MemoryMaintenanceStore(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException(
                "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    }

    internal MemoryMaintenanceStore(string connectionString) => _connectionString = connectionString;

    internal async Task EnsureDueRunsAsync(CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO memory_maintenance_runs (
                id, owner_user_id, agent_id, kind, cutoff_at, cursor_path)
            SELECT gen_random_uuid(), agent.owner_user_id, agent.id, kind.value, clock_timestamp(),
                   CASE WHEN kind.value = 'consolidate' THEN (
                       SELECT previous.cursor_path
                       FROM memory_maintenance_runs previous
                       WHERE previous.owner_user_id = agent.owner_user_id
                         AND previous.agent_id = agent.id
                         AND previous.kind = kind.value
                       ORDER BY previous.cutoff_at DESC, previous.created_at DESC, previous.id DESC
                       LIMIT 1)
                   END
            FROM agents agent
            CROSS JOIN (VALUES ('dream'), ('consolidate')) AS kind(value)
            WHERE NOT EXISTS (
                SELECT 1 FROM memory_maintenance_runs active
                WHERE active.owner_user_id = agent.owner_user_id
                  AND active.agent_id = agent.id
                  AND active.kind = kind.value
                  AND active.status IN ('pending', 'processing'))
              AND COALESCE((
                    SELECT max(previous.cutoff_at)
                    FROM memory_maintenance_runs previous
                    WHERE previous.owner_user_id = agent.owner_user_id
                      AND previous.agent_id = agent.id
                      AND previous.kind = kind.value), '-infinity'::timestamptz)
                  <= clock_timestamp() - interval '1 day'
            ON CONFLICT (owner_user_id, agent_id, kind)
                WHERE status IN ('pending', 'processing')
            DO NOTHING;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<MaintenanceRun?> ClaimAsync(CancellationToken cancellationToken = default)
    {
        const string sql = """
            WITH candidate AS (
                SELECT queued.id
                FROM memory_maintenance_runs queued
                WHERE ((queued.status = 'pending'
                        AND queued.available_at <= clock_timestamp())
                    OR (queued.status = 'processing'
                        AND queued.locked_at < clock_timestamp() - interval '30 minutes'))
                  AND (queued.kind = 'dream' OR NOT EXISTS (
                      SELECT 1
                      FROM memory_maintenance_runs dream
                      WHERE dream.owner_user_id = queued.owner_user_id
                        AND dream.agent_id = queued.agent_id
                        AND dream.kind = 'dream'
                        AND dream.status IN ('pending', 'processing')))
                ORDER BY queued.created_at,
                         CASE queued.kind WHEN 'dream' THEN 0 ELSE 1 END,
                         queued.id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            ), lease AS (SELECT gen_random_uuid() AS id)
            UPDATE memory_maintenance_runs run
            SET status = 'processing', locked_at = clock_timestamp(), lease_id = lease.id,
                updated_at = clock_timestamp()
            FROM candidate, lease
            WHERE run.id = candidate.id
            RETURNING run.id, run.owner_user_id, run.agent_id, run.kind,
                      run.cutoff_at, run.cursor_path, run.provider_calls,
                      run.processed_count, run.skipped_count, run.attempts, run.lease_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new MaintenanceRun(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetString(3) == "dream" ? MaintenanceKind.Dream : MaintenanceKind.Consolidate,
            reader.GetDateTime(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8),
            reader.GetInt32(9), reader.GetGuid(10));
    }

    internal async Task<IReadOnlyList<DreamMessage>> LoadDreamMessagesAsync(
        MaintenanceRun run,
        int limit,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT message.id, message.conversation_id, message.role,
                   message.content, message.created_at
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
              AND message.created_at <= @cutoff_at
              AND (message.role = 'user'
                   OR (message.role = 'assistant'
                       AND (message.run_id IS NULL OR run.status = 'succeeded')))
              AND NOT EXISTS (
                  SELECT 1 FROM memory_dream_receipts receipt
                  WHERE receipt.source_message_id = message.id)
            ORDER BY message.created_at, message.id
            LIMIT @limit;
            """;
        var messages = new List<DreamMessage>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("cutoff_at", run.CutoffAt);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            messages.Add(new DreamMessage(reader.GetGuid(0), reader.GetGuid(1),
                reader.GetString(2), reader.GetString(3), reader.GetDateTime(4)));
        await reader.DisposeAsync();
        if (messages.Count == 0) return messages;

        var attachments = messages.ToDictionary(message => message.Id,
            _ => new List<AttachmentIndexSource>());
        await using var attachmentCommand = new NpgsqlCommand("""
            SELECT message_id, original_file_name, kind, media_type, byte_length,
                   encode(sha256, 'hex'),
                   CASE WHEN lower(split_part(COALESCE(media_type, ''), ';', 1)) LIKE 'text/%'
                              OR lower(split_part(COALESCE(media_type, ''), ';', 1)) IN (
                                  'application/json', 'application/ld+json',
                                  'application/xml', 'application/yaml', 'application/x-yaml',
                                  'application/javascript', 'application/x-javascript')
                              OR lower(split_part(COALESCE(media_type, ''), ';', 1)) LIKE 'application/%+json'
                              OR lower(split_part(COALESCE(media_type, ''), ';', 1)) LIKE 'application/%+xml'
                        THEN substring(content from 1 for @text_prefix_bytes)
                        ELSE NULL END,
                   octet_length(content) > @text_prefix_bytes
            FROM message_attachments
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
            sources.Add(new AttachmentIndexSource(
                attachmentReader.GetString(1), attachmentReader.GetString(2),
                attachmentReader.IsDBNull(3) ? null : attachmentReader.GetString(3),
                attachmentReader.GetInt64(4), attachmentReader.GetString(5),
                attachmentReader.IsDBNull(6) ? null : attachmentReader.GetFieldValue<byte[]>(6),
                attachmentReader.GetBoolean(7)));
        }
        return messages.Select(message => message with
        {
            Content = AttachmentIndexProjection.Build(message.Content, attachments[message.Id])
        }).ToArray();
    }

    internal async Task<MaintenanceRun?> RegisterProviderCallAsync(
        MaintenanceRun run,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE memory_maintenance_runs
            SET provider_calls = provider_calls + 1, updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id
              AND provider_calls < @maximum_provider_calls
            RETURNING provider_calls;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddScopeParameters(command, run);
        command.Parameters.AddWithValue("maximum_provider_calls", MaxProviderCallsPerCycle);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is int providerCalls ? run with { ProviderCalls = providerCalls } : null;
    }

    internal async Task<bool> RecordDreamChunkAsync(
        MaintenanceRun run,
        IReadOnlyList<DreamMessage> messages,
        IReadOnlyList<DreamEdit> edits,
        CancellationToken cancellationToken = default)
    {
        if (messages.Count == 0) return false;
        var evidence = messages.ToDictionary(message => message.Id);
        if (edits.Any(edit => edit.EvidenceMessageIds.Count == 0
                || edit.EvidenceMessageIds.Any(id => !evidence.ContainsKey(id))))
            return false;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;

        foreach (var edit in edits)
        {
            var effectiveAt = edit.EvidenceMessageIds.Max(id => evidence[id].CreatedAt);
            await using var insert = new NpgsqlCommand("""
                INSERT INTO memory_write_candidates (
                    id, owner_user_id, agent_id, action, content, content_hash,
                    origin, effective_at, evidence_message_ids, dream_maintenance_run_id)
                VALUES (gen_random_uuid(), @owner_user_id, @agent_id, @action, @content,
                    @content_hash, 'dream', @effective_at, @evidence_message_ids, @run_id)
                ON CONFLICT (owner_user_id, agent_id, origin, action, content_hash)
                    WHERE status IN ('pending', 'processing')
                DO NOTHING;
                """, connection, transaction);
            insert.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            insert.Parameters.AddWithValue("agent_id", run.AgentId);
            insert.Parameters.AddWithValue("run_id", run.Id);
            insert.Parameters.AddWithValue("action", edit.Action.ToContractValue());
            insert.Parameters.AddWithValue("content", edit.Content);
            insert.Parameters.AddWithValue("content_hash", NpgsqlDbType.Bytea,
                SHA256.HashData(Encoding.UTF8.GetBytes(edit.Content)));
            insert.Parameters.AddWithValue("effective_at", effectiveAt);
            insert.Parameters.AddWithValue("evidence_message_ids", edit.EvidenceMessageIds.ToArray());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (await InsertReceiptsAsync(connection, transaction, run,
                messages, "processed", cancellationToken)
            != messages.Count)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        var terminal = run.ProviderCalls >= MaxProviderCallsPerCycle;
        var changed = await AdvanceRunAsync(connection, transaction, run,
            processed: messages.Count, skipped: 0,
            cursorPath: run.CursorPath, terminal, cancellationToken);
        if (!changed) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<bool> RecordOversizedDreamMessageAsync(
        MaintenanceRun run,
        DreamMessage message,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        if (await InsertReceiptsAsync(connection, transaction, run, [message],
                "skipped_oversized", cancellationToken) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        var changed = await AdvanceRunAsync(connection, transaction, run,
            processed: 0, skipped: 1,
            cursorPath: run.CursorPath, terminal: false, cancellationToken);
        if (!changed) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<IReadOnlyList<MemoryWikiStore.WikiPage>> LoadConsolidationPagesAsync(
        MaintenanceRun run,
        int limit,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id, path, title, markdown, created_at, updated_at
            FROM agent_memory_wiki_pages
            WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND updated_at <= @cutoff_at
              AND (@cursor_path::text IS NULL OR path > @cursor_path)
            ORDER BY path, id
            LIMIT @limit;
            """;
        var pages = new List<MemoryWikiStore.WikiPage>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("cutoff_at", run.CutoffAt);
        command.Parameters.AddWithValue("cursor_path", NpgsqlDbType.Text,
            (object?)run.CursorPath ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            pages.Add(new MemoryWikiStore.WikiPage(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetDateTime(4), reader.GetDateTime(5)));
        return pages;
    }

    internal async Task<bool> ApplyConsolidationAsync(
        MaintenanceRun run,
        IReadOnlyList<MemoryWikiStore.WikiPage> suppliedPages,
        IReadOnlyList<Guid> deletePageIds,
        string? cursorPath,
        bool providerCallRegistered,
        int? processedCount = null,
        CancellationToken cancellationToken = default)
    {
        var supplied = suppliedPages.ToDictionary(page => page.Id);
        if (deletePageIds.Count != deletePageIds.Distinct().Count()
            || deletePageIds.Any(id => !supplied.ContainsKey(id))) return false;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        await using (var observed = new NpgsqlCommand("""
            SELECT id, updated_at
            FROM agent_memory_wiki_pages
            WHERE id = ANY(@ids) AND owner_user_id = @owner_user_id AND agent_id = @agent_id
            FOR UPDATE;
            """, connection, transaction))
        {
            observed.Parameters.AddWithValue("ids", supplied.Keys.ToArray());
            observed.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            observed.Parameters.AddWithValue("agent_id", run.AgentId);
            var matched = 0;
            await using var reader = await observed.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!supplied.TryGetValue(reader.GetGuid(0), out var page)
                    || page.UpdatedAt != reader.GetDateTime(1))
                {
                    await reader.DisposeAsync();
                    await transaction.RollbackAsync(cancellationToken);
                    return false;
                }
                matched++;
            }
            if (matched != supplied.Count)
            {
                await reader.DisposeAsync();
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }
        foreach (var id in deletePageIds.Order())
        {
            var page = supplied[id];
            await using var delete = new NpgsqlCommand("""
                DELETE FROM agent_memory_wiki_pages
                WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
                  AND updated_at = @updated_at;
                """, connection, transaction);
            delete.Parameters.AddWithValue("id", id);
            delete.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            delete.Parameters.AddWithValue("agent_id", run.AgentId);
            delete.Parameters.AddWithValue("updated_at", page.UpdatedAt);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }
        var terminal = providerCallRegistered
            && run.ProviderCalls >= MaxProviderCallsPerCycle;
        var changed = await AdvanceRunAsync(connection, transaction, run,
            processedCount ?? suppliedPages.Count, 0, cursorPath, terminal, cancellationToken);
        if (!changed) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<bool> SkipOversizedConsolidationPageAsync(
        MaintenanceRun run,
        MemoryWikiStore.WikiPage page,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await LockLeaseAsync(connection, transaction, run, cancellationToken)) return false;
        var changed = await AdvanceRunAsync(connection, transaction, run,
            processed: 0, skipped: 1,
            cursorPath: page.Path, terminal: false, cancellationToken);
        if (!changed) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal Task<bool> CompleteAsync(MaintenanceRun run, CancellationToken cancellationToken = default) =>
        TransitionAsync(run, null, """
            UPDATE memory_maintenance_runs
            SET status = 'succeeded', completed_at = clock_timestamp(), locked_at = NULL,
                lease_id = NULL, cursor_path = NULL, last_error = NULL,
                updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    internal Task<bool> ReleaseAsync(MaintenanceRun run, CancellationToken cancellationToken = default) =>
        TransitionAsync(run, null, """
            UPDATE memory_maintenance_runs
            SET status = 'pending', available_at = clock_timestamp(), locked_at = NULL,
                lease_id = NULL, updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, cancellationToken);

    internal async Task<bool> FailOrRetryAsync(
        MaintenanceRun run,
        string error,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE memory_maintenance_runs
            SET status = CASE
                    WHEN attempts + 1 >= @maximum_attempts
                         OR provider_calls >= @maximum_provider_calls THEN 'failed'
                    ELSE 'pending'
                END,
                attempts = attempts + 1,
                completed_at = CASE
                    WHEN attempts + 1 >= @maximum_attempts
                         OR provider_calls >= @maximum_provider_calls
                        THEN clock_timestamp()
                    ELSE NULL
                END,
                available_at = CASE
                    WHEN attempts + 1 >= @maximum_attempts
                         OR provider_calls >= @maximum_provider_calls THEN available_at
                    ELSE clock_timestamp()
                        + make_interval(secs => LEAST(900, (attempts + 1) * 30))
                END,
                locked_at = NULL, lease_id = NULL, last_error = @error,
                updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddScopeParameters(command, run);
        command.Parameters.AddWithValue("error",
            error.Length <= 1_000 ? error : error[..1_000]);
        command.Parameters.AddWithValue("maximum_attempts", MaxAttempts);
        command.Parameters.AddWithValue("maximum_provider_calls", MaxProviderCallsPerCycle);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    internal async Task<MaintenanceStatus> GetStatusAsync(
        Guid ownerUserId,
        Guid agentId,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM agents WHERE id = @agent_id AND owner_user_id = @owner_user_id);
            SELECT
              (SELECT count(*) FROM agent_memory_wiki_pages page
               WHERE page.owner_user_id = @owner_user_id AND page.agent_id = @agent_id),
              (SELECT count(*) FROM messages message
               JOIN conversations conversation
                 ON conversation.id = message.conversation_id
                AND conversation.owner_user_id = message.owner_user_id
               LEFT JOIN runs run ON run.id = message.run_id
               WHERE message.owner_user_id = @owner_user_id
                 AND conversation.agent_id = @agent_id
                 AND (message.role = 'user' OR (message.role = 'assistant'
                     AND (message.run_id IS NULL OR run.status = 'succeeded')))
                 AND NOT EXISTS (SELECT 1 FROM memory_dream_receipts receipt
                     WHERE receipt.source_message_id = message.id)),
              (SELECT max(completed_at) FROM memory_maintenance_runs
               WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
                 AND kind = 'dream' AND status = 'succeeded'),
              (SELECT max(completed_at) FROM memory_maintenance_runs
               WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
                 AND kind = 'consolidate' AND status = 'succeeded');
            SELECT DISTINCT ON (kind)
                   kind, status, cutoff_at, provider_calls, processed_count, skipped_count,
                   attempts, available_at, last_error, created_at, updated_at, completed_at
            FROM memory_maintenance_runs
            WHERE owner_user_id = @owner_user_id AND agent_id = @agent_id
            ORDER BY kind, created_at DESC, id DESC;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return new MaintenanceStatus(false, 0, 0, null, null, []);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var pageCount = reader.GetInt64(0);
        var backlog = reader.GetInt64(1);
        DateTime? lastDreamSuccess = reader.IsDBNull(2) ? null : reader.GetDateTime(2);
        DateTime? lastConsolidationSuccess = reader.IsDBNull(3) ? null : reader.GetDateTime(3);
        await reader.NextResultAsync(cancellationToken);
        var runs = new List<MaintenanceRunStatus>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            var kind = reader.GetString(0);
            if (!seen.Add(kind)) continue;
            runs.Add(new MaintenanceRunStatus(kind, reader.GetString(1), reader.GetDateTime(2),
                reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6),
                reader.GetDateTime(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetDateTime(9), reader.GetDateTime(10),
                reader.IsDBNull(11) ? null : reader.GetDateTime(11)));
        }
        return new MaintenanceStatus(
            true, pageCount, backlog, lastDreamSuccess, lastConsolidationSuccess, runs);
    }

    private static async Task<int> InsertReceiptsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRun run,
        IReadOnlyList<DreamMessage> messages,
        string outcome,
        CancellationToken cancellationToken)
    {
        var inserted = 0;
        foreach (var message in messages)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO memory_dream_receipts (
                    source_message_id, owner_user_id, agent_id, maintenance_run_id,
                    outcome, content_hash, projection_version)
                SELECT message.id, @owner_user_id, @agent_id, @run_id,
                       @outcome, @content_hash, @projection_version
                FROM messages message
                JOIN conversations conversation
                  ON conversation.id = message.conversation_id
                 AND conversation.owner_user_id = message.owner_user_id
                 AND conversation.agent_id = @agent_id
                WHERE message.id = @message_id
                  AND message.owner_user_id = @owner_user_id
                ON CONFLICT (source_message_id) DO NOTHING;
                """, connection, transaction);
            command.Parameters.AddWithValue("message_id", message.Id);
            command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
            command.Parameters.AddWithValue("agent_id", run.AgentId);
            command.Parameters.AddWithValue("run_id", run.Id);
            command.Parameters.AddWithValue("outcome", outcome);
            command.Parameters.AddWithValue("content_hash", NpgsqlDbType.Bytea,
                SHA256.HashData(Encoding.UTF8.GetBytes(message.Content)));
            command.Parameters.AddWithValue(
                "projection_version", AttachmentIndexProjection.Version);
            inserted += await command.ExecuteNonQueryAsync(cancellationToken);
        }
        return inserted;
    }

    private static async Task<bool> LockLeaseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRun run,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id FROM memory_maintenance_runs
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id
            FOR UPDATE;
            """, connection, transaction);
        AddScopeParameters(command, run);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid;
    }

    private static async Task<bool> AdvanceRunAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MaintenanceRun run,
        int processed,
        int skipped,
        string? cursorPath,
        bool terminal,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE memory_maintenance_runs
            SET status = CASE WHEN @terminal THEN 'succeeded' ELSE 'pending' END,
                processed_count = processed_count + @processed,
                skipped_count = skipped_count + @skipped,
                cursor_path = @cursor_path,
                completed_at = CASE WHEN @terminal THEN clock_timestamp() ELSE NULL END,
                available_at = clock_timestamp(), locked_at = NULL, lease_id = NULL,
                last_error = NULL, updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id AND agent_id = @agent_id
              AND status = 'processing' AND lease_id = @lease_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("terminal", terminal);
        command.Parameters.AddWithValue("processed", processed);
        command.Parameters.AddWithValue("skipped", skipped);
        command.Parameters.AddWithValue("cursor_path", NpgsqlDbType.Text,
            (object?)cursorPath ?? DBNull.Value);
        command.Parameters.AddWithValue("id", run.Id);
        command.Parameters.AddWithValue("owner_user_id", run.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", run.AgentId);
        command.Parameters.AddWithValue("lease_id", run.LeaseId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task<bool> TransitionAsync(
        MaintenanceRun run,
        string? error,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddScopeParameters(command, run);
        if (error is not null)
            command.Parameters.AddWithValue("error", error.Length <= 1_000 ? error : error[..1_000]);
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
        Guid Id, Guid OwnerUserId, Guid AgentId, MaintenanceKind Kind,
        DateTime CutoffAt, string? CursorPath, int ProviderCalls,
        int ProcessedCount, int SkippedCount, int Attempts, Guid LeaseId);
    internal sealed record DreamMessage(
        Guid Id, Guid ConversationId, string Role, string Content, DateTime CreatedAt);
    internal sealed record DreamEdit(
        MemoryEditAction Action, string Content, IReadOnlyList<Guid> EvidenceMessageIds);
    internal sealed record MaintenanceStatus(
        bool Exists, long PageCount, long DreamBacklog,
        DateTime? LastDreamSuccessAt, DateTime? LastConsolidationSuccessAt,
        IReadOnlyList<MaintenanceRunStatus> Runs);
    internal sealed record MaintenanceRunStatus(
        string Kind, string Status, DateTime CutoffAt, int ProviderCalls,
        int ProcessedCount, int SkippedCount, int Attempts, DateTime AvailableAt,
        string? LastError, DateTime CreatedAt, DateTime UpdatedAt, DateTime? CompletedAt);
}
