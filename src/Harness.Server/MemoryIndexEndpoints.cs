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
            RetryRequest request, MemoryStore store, CurrentIdentity identity, CancellationToken token) =>
        {
            if (request.SourceMessageIds is not { Count: >= 1 and <= 100 } ids
                || ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Count)
                return Results.BadRequest(new { error = "Select 1 to 100 distinct source message IDs." });
            var result = await store.RetryQuarantinedAsync(identity.User.Id, agentId, ids, token);
            return result switch
            {
                MemoryStore.IndexRetryResult.NotFound => Results.NotFound(new { error = "Memory index source not found." }),
                MemoryStore.IndexRetryResult.Conflict => Results.Conflict(new { error = "Selected jobs are no longer quarantined." }),
                _ => Results.Ok(new { retried = ids.Count })
            };
        });
    }
    internal sealed record RetryRequest(IReadOnlyList<Guid>? SourceMessageIds);
}

internal sealed partial class MemoryStore
{
    internal sealed record IndexFailure(Guid SourceMessageId, int Attempts, string FailureKind,
        string ErrorCode, string Error, DateTime UpdatedAt, long HistoricalAttempts);
    internal sealed record IndexStatus(long Pending, long Running, long Retrying, long Quarantined,
        int MaxAttempts, IReadOnlyList<IndexFailure> Failures);
    internal enum IndexRetryResult { Retried, NotFound, Conflict }

    internal async Task<IndexStatus?> GetIndexStatusAsync(Guid owner, Guid agent, CancellationToken token = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner", connection, transaction))
        {
            exists.Parameters.AddWithValue("agent", agent); exists.Parameters.AddWithValue("owner", owner);
            if (await exists.ExecuteScalarAsync(token) is null) return null;
        }
        long pending, running, retrying, quarantined;
        await using (var counts = new NpgsqlCommand("""
            SELECT count(*) FILTER(WHERE job.quarantined_at IS NULL AND job.locked_at IS NULL AND job.failure_attempts=0),
                   count(*) FILTER(WHERE job.quarantined_at IS NULL AND job.locked_at IS NOT NULL),
                   count(*) FILTER(WHERE job.quarantined_at IS NULL AND job.locked_at IS NULL AND job.failure_attempts>0),
                   count(*) FILTER(WHERE job.quarantined_at IS NOT NULL)
            FROM memory_index_jobs job JOIN messages message ON message.id=job.source_message_id
            JOIN conversations conversation ON conversation.id=message.conversation_id
            WHERE conversation.owner_user_id=@owner AND conversation.agent_id=@agent;
            """, connection, transaction))
        {
            counts.Parameters.AddWithValue("owner", owner); counts.Parameters.AddWithValue("agent", agent);
            await using var reader = await counts.ExecuteReaderAsync(token); await reader.ReadAsync(token);
            pending = reader.GetInt64(0); running = reader.GetInt64(1); retrying = reader.GetInt64(2); quarantined = reader.GetInt64(3);
        }
        var failures = new List<IndexFailure>();
        await using (var list = new NpgsqlCommand("""
            SELECT job.source_message_id,job.failure_attempts,job.failure_kind,job.failure_code,job.last_error,job.updated_at,job.attempts
            FROM memory_index_jobs job JOIN messages message ON message.id=job.source_message_id
            JOIN conversations conversation ON conversation.id=message.conversation_id
            WHERE conversation.owner_user_id=@owner AND conversation.agent_id=@agent AND job.quarantined_at IS NOT NULL
            ORDER BY job.updated_at DESC,job.source_message_id LIMIT 100;
            """, connection, transaction))
        {
            list.Parameters.AddWithValue("owner", owner); list.Parameters.AddWithValue("agent", agent);
            await using var reader = await list.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) failures.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetDateTime(5), reader.GetInt64(6)));
        }
        await transaction.CommitAsync(token);
        return new(pending, running, retrying, quarantined, MemoryIndexFailurePolicy.MaxAttempts, failures);
    }

    // The sorted row locks make validation and acknowledgement one all-or-none
    // owner-scoped transaction. The POST schedules work; it never embeds inline.
    internal async Task<IndexRetryResult> RetryQuarantinedAsync(Guid owner, Guid agent,
        IReadOnlyList<Guid> ids, CancellationToken token = default)
    {
        if (ids.Count is < 1 or > 100 || ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Count)
            throw new ArgumentException("Invalid memory index recovery selection.", nameof(ids));
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var found = 0; var valid = true;
        await using (var check = new NpgsqlCommand("""
            SELECT job.quarantined_at IS NOT NULL AND job.locked_at IS NULL AND job.lease_id IS NULL AND job.attempts<@history_limit
            FROM memory_index_jobs job JOIN messages message ON message.id=job.source_message_id
            JOIN conversations conversation ON conversation.id=message.conversation_id
            WHERE conversation.owner_user_id=@owner AND conversation.agent_id=@agent AND job.source_message_id=ANY(@ids)
            ORDER BY job.source_message_id FOR UPDATE OF job;
            """, connection, transaction))
        {
            check.Parameters.AddWithValue("owner", owner); check.Parameters.AddWithValue("agent", agent);
            check.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.ToArray());
            check.Parameters.AddWithValue("history_limit", ProviderTelemetryContract.MaxJsonSafeInteger);
            await using var reader = await check.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) { found++; valid &= reader.GetBoolean(0); }
        }
        if (found != ids.Count) return IndexRetryResult.NotFound;
        if (!valid) return IndexRetryResult.Conflict;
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
