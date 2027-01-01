using Npgsql;
using NpgsqlTypes;

internal static class MemoryIndexEndpoints
{
    internal static void MapMemoryIndex(this WebApplication app)
    {
        app.MapGet("/api/agents/{agentId:guid}/memory-index", async (Guid agentId, MemoryStore store,
            CurrentIdentity identity, CancellationToken token) =>
        {
            var status = await store.GetIndexStatusAsync(identity.User.Id, agentId, token);
            return status is null ? Results.NotFound(new { error = "Agent not found." }) : Results.Ok(status);
        });
        app.MapPost("/api/agents/{agentId:guid}/memory-index/retry", async (Guid agentId,
            RetryRequest request, MemoryStore store, MemoryIndexWakeSignal wake, CurrentIdentity identity, CancellationToken token) =>
        {
            if (request.SourceMessageIds is not { Count: >= 1 and <= 100 } ids
                || ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Count)
                return Results.BadRequest(new { error = "Select 1 to 100 distinct source message IDs." });
            var result = await store.RetryQuarantinedAsync(identity.User.Id, agentId, ids, token);
            if (result == MemoryStore.IndexRetryResult.Retried) wake.Signal();
            return result switch
            {
                MemoryStore.IndexRetryResult.NotFound => Results.NotFound(new { error = "Memory index source not found." }),
                MemoryStore.IndexRetryResult.Conflict => Results.Conflict(new { error = "Selected sources are neither retryable quarantined jobs nor current malformed Ready-state vector caches." }),
                _ => Results.Ok(new { retried = ids.Count })
            };
        });
    }
    internal sealed record RetryRequest(IReadOnlyList<Guid>? SourceMessageIds);
}

internal sealed partial class MemoryStore
{
    // The conversation, role and time identify the source to its owner; its text is never exposed.
    internal sealed record IndexFailure(Guid SourceMessageId, int Attempts, string FailureKind,
        string ErrorCode, string Error, DateTime UpdatedAt, long HistoricalAttempts,
        Guid ConversationId, string ConversationTitle, string Role, DateTime MessageCreatedAt);
    // Indexed counts the agent's messages that conversation recall can currently find.
    internal sealed record IndexStatus(long Pending, long Running, long Retrying, long Quarantined,
        int MaxAttempts, IReadOnlyList<IndexFailure> Failures, long Indexed);
    internal enum IndexRetryResult { Retried, NotFound, Conflict }

    internal async Task<IndexStatus?> GetIndexStatusAsync(Guid owner, Guid agent, CancellationToken token = default)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, token, System.Data.IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner", connection, transaction))
        {
            exists.Parameters.AddWithValue("agent", agent); exists.Parameters.AddWithValue("owner", owner);
            if (await exists.ExecuteScalarAsync(token) is null) return null;
        }
        long pending, running, retrying, quarantined, indexed;
        // Indexed applies recall's own conditions (SearchSql): a vector of a former profile, of a changed message whose job
        // waits, or of a rewound or forgotten message is stored but not found.
        await using (var counts = new NpgsqlCommand($"""
            SELECT count(*) FILTER(WHERE job.quarantined_at IS NULL AND job.locked_at IS NULL AND job.failure_attempts=0),
                   count(*) FILTER(WHERE job.quarantined_at IS NULL AND job.locked_at IS NOT NULL),
                   count(*) FILTER(WHERE job.quarantined_at IS NULL AND job.locked_at IS NULL AND job.failure_attempts>0),
                   count(*) FILTER(WHERE job.quarantined_at IS NOT NULL),
                   (SELECT count(*) FROM agent_memories memory JOIN messages source ON source.id=memory.source_message_id
                    WHERE memory.owner_user_id=@owner AND memory.agent_id=@agent AND memory.index_version=@version
                      AND memory.embedding_provider_fingerprint=(
                          SELECT harness_embedding_profile_fingerprint(provider) FROM provider_defaults defaults
                          JOIN providers provider ON provider.id=defaults.default_embedding_provider_id
                              AND provider.owner_user_id IS NULL AND provider.enabled
                          WHERE defaults.owner_user_id IS NULL)
                      AND {TranscriptVisibility.MessageSql("source")}
                      AND NOT EXISTS(SELECT 1 FROM memory_index_jobs waiting WHERE waiting.source_message_id=source.id)
                      AND NOT EXISTS(SELECT 1 FROM agent_memory_recall_suppressions suppression
                          WHERE suppression.owner_user_id=@owner AND suppression.agent_id=@agent
                            AND suppression.memory_id IN(memory.memory_id,source.id)))
            FROM memory_index_jobs job JOIN messages message ON message.id=job.source_message_id
            JOIN conversations conversation ON conversation.id=message.conversation_id
            WHERE conversation.owner_user_id=@owner AND conversation.agent_id=@agent;
            """, connection, transaction))
        {
            counts.Parameters.AddWithValue("owner", owner); counts.Parameters.AddWithValue("agent", agent);
            counts.Parameters.AddWithValue("version", AttachmentIndexProjection.Version);
            await using var reader = await counts.ExecuteReaderAsync(token); await reader.ReadAsync(token);
            pending = reader.GetInt64(0); running = reader.GetInt64(1); retrying = reader.GetInt64(2); quarantined = reader.GetInt64(3); indexed = reader.GetInt64(4);
        }
        var failures = new List<IndexFailure>();
        await using (var list = new NpgsqlCommand("""
            SELECT job.source_message_id,job.failure_attempts,job.failure_kind,job.failure_code,job.last_error,job.updated_at,job.attempts,
                   conversation.id,conversation.title,message.role,message.created_at
            FROM memory_index_jobs job JOIN messages message ON message.id=job.source_message_id
            JOIN conversations conversation ON conversation.id=message.conversation_id
            WHERE conversation.owner_user_id=@owner AND conversation.agent_id=@agent AND job.quarantined_at IS NOT NULL
            ORDER BY job.updated_at DESC,job.source_message_id LIMIT 100;
            """, connection, transaction))
        {
            list.Parameters.AddWithValue("owner", owner); list.Parameters.AddWithValue("agent", agent);
            await using var reader = await list.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) failures.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetDateTime(5), reader.GetInt64(6),
                reader.GetGuid(7), reader.GetString(8), reader.GetString(9), reader.GetDateTime(10)));
        }
        await transaction.CommitAsync(token);
        return new(pending, running, retrying, quarantined, MemoryIndexFailurePolicy.MaxAttempts, failures, indexed);
    }

    // The sorted row locks make validation and acknowledgement one all-or-none
    // owner-scoped transaction. The POST schedules work; it never embeds inline.
    internal async Task<IndexRetryResult> RetryQuarantinedAsync(Guid owner, Guid agent,
        IReadOnlyList<Guid> ids, CancellationToken token = default)
    {
        if (ids.Count is < 1 or > 100 || ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Count)
            throw new ArgumentException("Invalid memory index recovery selection.", nameof(ids));
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        void AddScope(NpgsqlCommand command)
        {
            command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.ToArray());
        }
        // Source writers lock source rows before their derived jobs. Keep that
        // order, including attachments, before touching any retry/cache state.
        var owned = new HashSet<Guid>();
        await using (var sources = new NpgsqlCommand("""
            SELECT message.id FROM messages message
            JOIN conversations conversation ON conversation.id=message.conversation_id
                AND conversation.owner_user_id=message.owner_user_id
            WHERE message.owner_user_id=@owner AND conversation.agent_id=@agent
                AND message.role IN ('user','assistant') AND message.id=ANY(@ids)
            ORDER BY message.id FOR SHARE OF message;
            """, connection, transaction))
        {
            AddScope(sources);
            await using var reader = await sources.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) owned.Add(reader.GetGuid(0));
        }
        if (owned.Count != ids.Count) return IndexRetryResult.NotFound;
        await using (var attachments = new NpgsqlCommand("""
            SELECT id FROM message_attachments WHERE message_id=ANY(@ids)
            ORDER BY id FOR SHARE;
            """, connection, transaction))
        {
            attachments.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.ToArray());
            await using var reader = await attachments.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) { }
        }
        var valid = true;
        var existing = new HashSet<Guid>();
        await using (var check = new NpgsqlCommand("""
            SELECT job.source_message_id,
                job.quarantined_at IS NOT NULL AND job.locked_at IS NULL AND job.lease_id IS NULL AND job.attempts<@history_limit
            FROM memory_index_jobs job JOIN messages message ON message.id=job.source_message_id
            JOIN conversations conversation ON conversation.id=message.conversation_id
            WHERE conversation.owner_user_id=@owner AND conversation.agent_id=@agent AND job.source_message_id=ANY(@ids)
            ORDER BY job.source_message_id FOR UPDATE OF job;
            """, connection, transaction))
        {
            AddScope(check);
            check.Parameters.AddWithValue("history_limit", ProviderTelemetryContract.MaxJsonSafeInteger);
            await using var reader = await check.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) { existing.Add(reader.GetGuid(0)); valid &= reader.GetBoolean(1); }
        }
        if (!valid) return IndexRetryResult.Conflict;
        var readyIds = ids.Where(id => !existing.Contains(id)).Order().ToArray();
        var ready = new Dictionary<Guid, (Guid Memory, byte[] Fingerprint)>();
        if (readyIds.Length > 0)
        {
            var cachesSql = $$"""
                SELECT memory.source_message_id,memory.memory_id,memory.embedding_provider_fingerprint
                FROM agent_memories memory JOIN messages message ON message.id=memory.source_message_id
                JOIN conversations conversation ON conversation.id=message.conversation_id
                    AND conversation.owner_user_id=message.owner_user_id
                JOIN provider_defaults defaults ON defaults.owner_user_id IS NULL
                JOIN providers provider ON provider.id=defaults.default_embedding_provider_id
                    AND provider.owner_user_id IS NULL AND provider.enabled
                WHERE memory.source_message_id=ANY(@ready) AND message.owner_user_id=@owner AND conversation.agent_id=@agent
                    AND memory.owner_user_id=@owner AND memory.agent_id=@agent AND memory.conversation_id=message.conversation_id
                    AND memory.role=message.role AND memory.index_version=@version
                    AND memory.embedding_provider=provider.id::text AND memory.embedding_model={{ProviderUsage.ModelSql("provider", ProviderPurpose.Embedding)}}
                    AND memory.embedding_dimensions=provider.embedding_dimensions
                    AND memory.embedding_provider_fingerprint=harness_embedding_profile_fingerprint(provider)
                    AND NOT EXISTS(SELECT 1 FROM memory_index_retirements retirement WHERE retirement.source_message_id=message.id)
                    AND NOT EXISTS(SELECT 1 FROM agent_memory_recall_suppressions suppression
                        WHERE suppression.owner_user_id=@owner AND suppression.agent_id=@agent
                          AND suppression.memory_id IN(memory.memory_id,message.id))
                    AND (memory.embedding OPERATOR(public.<=>) memory.embedding='NaN'::double precision
                        OR EXISTS(SELECT 1 FROM agent_memory_embedding_chunks chunk
                            WHERE chunk.source_message_id=memory.source_message_id
                              AND chunk.embedding OPERATOR(public.<=>) chunk.embedding='NaN'::double precision))
                ORDER BY memory.source_message_id
                """;
            await using (var caches = new NpgsqlCommand(cachesSql + ";", connection, transaction))
            {
                AddScope(caches);
                caches.Parameters.AddWithValue("ready", NpgsqlDbType.Array | NpgsqlDbType.Uuid, readyIds);
                caches.Parameters.AddWithValue("version", AttachmentIndexProjection.Version);
                await using var reader = await caches.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) ready.Add(reader.GetGuid(0), (reader.GetGuid(1), reader.GetFieldValue<byte[]>(2)));
            }
            if (ready.Count != readyIds.Length) return IndexRetryResult.Conflict;
            var fingerprint = ready.Values.First().Fingerprint;
            if (ready.Values.Any(item => !item.Fingerprint.AsSpan().SequenceEqual(fingerprint)))
                return IndexRetryResult.Conflict;
            await using (var schedule = new NpgsqlCommand("""
                INSERT INTO memory_index_jobs(source_message_id,memory_id,provider_fingerprint)
                SELECT source,memory,(
                    -- A job is keyed by its attempt identity (EmbeddingIndexProfile).
                    SELECT harness_embedding_attempt_fingerprint(provider) FROM provider_defaults defaults
                    JOIN providers provider ON provider.id=defaults.default_embedding_provider_id
                        AND provider.owner_user_id IS NULL
                    WHERE defaults.owner_user_id IS NULL AND harness_embedding_profile_fingerprint(provider)=@fingerprint)
                FROM unnest(@ready::uuid[],@memories::uuid[]) AS entry(source,memory)
                ON CONFLICT(source_message_id) DO NOTHING;
                """, connection, transaction))
            {
                schedule.Parameters.AddWithValue("ready", NpgsqlDbType.Array | NpgsqlDbType.Uuid, readyIds);
                schedule.Parameters.AddWithValue("memories", NpgsqlDbType.Array | NpgsqlDbType.Uuid, readyIds.Select(id => ready[id].Memory).ToArray());
                schedule.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, fingerprint);
                schedule.Parameters.AddWithValue("owner", owner);
                // A backfill/source change may have inserted a new job after
                // the earlier read. Roll back the whole selection, never revoke it.
                if (await schedule.ExecuteNonQueryAsync(token) != readyIds.Length) return IndexRetryResult.Conflict;
            }
            // Own all new job rows before cache locks, matching publication's
            // job-before-cache order. Recheck after a concurrent publisher that
            // completed/deleted its job while the initial selection was read.
            var checkedCaches = 0;
            await using (var caches = new NpgsqlCommand(cachesSql + " FOR UPDATE OF memory;", connection, transaction))
            {
                AddScope(caches);
                caches.Parameters.AddWithValue("ready", NpgsqlDbType.Array | NpgsqlDbType.Uuid, readyIds);
                caches.Parameters.AddWithValue("version", AttachmentIndexProjection.Version);
                await using var reader = await caches.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    if (!ready.TryGetValue(reader.GetGuid(0), out var expected) || reader.GetGuid(1) != expected.Memory
                        || !reader.GetFieldValue<byte[]>(2).AsSpan().SequenceEqual(expected.Fingerprint))
                        return IndexRetryResult.Conflict;
                    checkedCaches++;
                }
            }
            if (checkedCaches != readyIds.Length) return IndexRetryResult.Conflict;
            var projected = await LoadSourcesAsync(readyIds, token, connection, transaction);
            if (projected.Count != readyIds.Length || projected.Values.Any(source => source.OwnerUserId != owner
                || source.AgentId != agent || source.Memory is not { ContentHash: { } hash } memory
                || source.Content != memory.Content
                || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(hash,
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.Content)))))
                return IndexRetryResult.Conflict;
            if (!await EmbeddingIndexProfile.LockCurrentAsync(connection, transaction, fingerprint, token))
                return IndexRetryResult.Conflict;
            await using var remove = new NpgsqlCommand("DELETE FROM agent_memories WHERE source_message_id=ANY(@ready)", connection, transaction);
            remove.Parameters.AddWithValue("ready", NpgsqlDbType.Array | NpgsqlDbType.Uuid, readyIds);
            if (await remove.ExecuteNonQueryAsync(token) != readyIds.Length)
                throw new InvalidOperationException("Memory recovery changed an inconsistent number of caches.");
        }
        await using var update = new NpgsqlCommand("""
            UPDATE memory_index_jobs SET failure_attempts=0,failure_kind=NULL,failure_code=NULL,quarantined_at=NULL,
                last_error=NULL,available_at=clock_timestamp(),updated_at=clock_timestamp()
            WHERE source_message_id=ANY(@ids);
            """, connection, transaction);
        update.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.ToArray());
        if (await update.ExecuteNonQueryAsync(token) != ids.Count) throw new InvalidOperationException("Memory recovery changed an inconsistent number of jobs.");
        await transaction.CommitAsync(token);
        return IndexRetryResult.Retried;
    }
}
