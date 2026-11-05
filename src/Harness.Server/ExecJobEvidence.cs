using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

// Persist a bounded observation, never a claim that interrupted execution finished.
// The snapshot is immutable even when the original workspace logs later change.
internal static class ExecJobEvidence
{
    private const string EnrolledSource = """
        (j.completed_at>=s.learning_started_at OR EXISTS(
            SELECT 1 FROM runs r JOIN skill_learning_scopes cursor ON cursor.scope_id=r.execution_scope_id
            WHERE r.id=j.originating_run_id AND cursor.history_after_at IS NOT NULL))
        """;

    internal static async Task CaptureAsync(string connectionString, ExecutionRootResolver roots,
        Guid ownerUserId, Guid jobId, bool drained, CancellationToken token, DateTime? recoveredBefore = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using var fence = new NpgsqlCommand($$"""
            SELECT c.id FROM conversations c JOIN exec_jobs j ON j.conversation_id=c.id
            JOIN user_skill_settings s ON s.owner_user_id=j.owner_user_id
            WHERE j.id=@id AND j.owner_user_id=@owner AND s.mode<>'disabled' AND j.learning_evidence_at IS NULL AND {{EnrolledSource}}
            FOR UPDATE OF c;
            """, connection, transaction);
        fence.Parameters.AddWithValue("id", jobId);
        fence.Parameters.AddWithValue("owner", ownerUserId);
        if (await fence.ExecuteScalarAsync(token) is not Guid conversation) return;
        // Serialize opt-out with publication after acquiring the conversation fence.
        await using (var settings = new NpgsqlCommand($$"""
            SELECT s.mode FROM user_skill_settings s JOIN exec_jobs j ON j.owner_user_id=s.owner_user_id
            WHERE j.id=@id AND {{EnrolledSource}} FOR SHARE OF s;
            """, connection, transaction))
        {
            settings.Parameters.AddWithValue("id", jobId);
            if (await settings.ExecuteScalarAsync(token) is not string mode || mode == "disabled") return;
        }
        await using var read = new NpgsqlCommand("""
            SELECT agent_id,tool_execution_id,command,status,exit_code,error,
                   stdout_path,stderr_path,stdout_bytes,stderr_bytes,started_at,output_drained
            FROM exec_jobs WHERE id=@id AND learning_evidence_at IS NULL
              AND status NOT IN ('queued','running') FOR UPDATE;
            """, connection, transaction);
        read.Parameters.AddWithValue("id", jobId);
        string snapshot;
        await using (var reader = await read.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return;
            var status = reader.GetString(3);
            // Cancellation can become visible before the worker has drained output.
            if (!drained && status == "cancelled" && !reader.IsDBNull(10) && reader.IsDBNull(11)
                && (recoveredBefore is null || reader.GetDateTime(10) >= recoveredBefore.Value)) return;
            var readableOutput = drained || status is "succeeded" or "failed" or "timed_out" or "execution_failed";
            // Evidence reads must not initialize or repair an execution root. The confined
            // reader rejects missing, replaced, or symbolic-link workspace directories.
            var workspace = readableOutput ? await ResolveEvidenceRootAsync(roots, ownerDb.OwnerUserId, reader.GetGuid(0), conversation, jobId, token) : null;
            var stdout = readableOutput ? Read(workspace!, conversation, jobId,
                reader.IsDBNull(6) ? null : reader.GetString(6), "stdout.log") : null;
            var stderr = readableOutput ? Read(workspace!, conversation, jobId,
                reader.IsDBNull(7) ? null : reader.GetString(7), "stderr.log") : null;
            snapshot = JsonSerializer.Serialize(new
            {
                job_id = jobId,
                tool_execution_id = reader.GetGuid(1),
                command = reader.GetString(2),
                status,
                exit_code = reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4),
                error = reader.IsDBNull(5) ? null : reader.GetString(5),
                output_finalized = drained,
                provenance = drained ? "drained_completion" : "retained_log_observation",
                stdout_bytes = reader.GetInt64(8),
                stderr_bytes = reader.GetInt64(9),
                stdout,
                stderr
            });
        }
        await using var save = new NpgsqlCommand("""
            UPDATE exec_jobs SET learning_evidence=@snapshot,
                learning_evidence_at=GREATEST(clock_timestamp(),
                    (SELECT goal_evidence_fence+interval '1 microsecond' FROM conversations WHERE id=@conversation))
            WHERE id=@id AND learning_evidence_at IS NULL;
            """, connection, transaction);
        save.Parameters.AddWithValue("snapshot", NpgsqlDbType.Jsonb, snapshot);
        save.Parameters.AddWithValue("conversation", conversation);
        save.Parameters.AddWithValue("id", jobId);
        await save.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    // Up to 16 jobs per active owner each pass. A deadline or an owner's unavailable root ends the pass;
    // the rotation starts the next one past that owner, so it cannot hold back the others.
    internal static async Task BackfillAsync(string connectionString, ExecutionRootResolver roots, CancellationToken token,
        DateTime? recoveredBefore = null, OwnerRotation? rotation = null)
    {
        rotation ??= new();
        foreach (var ownerUserId in rotation.Order(await AccountDirectory.ActiveOwnersAsync(connectionString, token)))
        {
            rotation.Served(ownerUserId);
            var ids = new List<Guid>();
            await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
            {
                await using var command = new NpgsqlCommand($$"""
                    SELECT j.id FROM exec_jobs j JOIN user_skill_settings s ON s.owner_user_id=j.owner_user_id
                    WHERE j.owner_user_id=@owner AND s.mode<>'disabled' AND j.learning_evidence_at IS NULL AND {{EnrolledSource}}
                      AND j.status NOT IN ('queued','running')
                      AND (j.status<>'cancelled' OR j.started_at IS NULL OR j.output_drained IS NOT NULL OR j.started_at<@recovered)
                    ORDER BY j.completed_at,j.id LIMIT 16;
                    """, ownerDb.Connection);
                command.Parameters.AddWithValue("owner", ownerUserId);
                command.Parameters.AddWithValue("recovered", NpgsqlDbType.TimestampTz, (object?)recoveredBefore ?? DBNull.Value);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) ids.Add(reader.GetGuid(0));
            }
            foreach (var id in ids) await CaptureAsync(connectionString, roots, ownerUserId, id, false, token, recoveredBefore);
        }
    }

    // An unavailable root (an offline project share, an invalid binding) leaves the evidence
    // pending for a later pass. It is an IOException so every capture caller reports it as such,
    // instead of an unhandled failure that would stop the background job worker.
    private static async Task<string> ResolveEvidenceRootAsync(ExecutionRootResolver roots, Guid owner, Guid agent, Guid conversation,
        Guid job, CancellationToken token)
    {
        try { return (await roots.ResolveAsync(owner, agent, conversation, token)).ServerPath; }
        catch (InvalidOperationException unavailable)
        {
            throw new IOException($"The execution root of background job {job:D} is unavailable; its evidence remains pending: "
                + TextBounds.BoundDiagnostic(unavailable.Message, 300), unavailable);
        }
    }

    private static object Read(string workspace, Guid conversation, Guid job, string? path, string name)
    {
        if (path is null || ExecJobStore.VisibleOutputPath(conversation, job, path, name) is null)
            return new { available = false };
        try
        {
            using var stream = WorkspaceFileSystem.OpenFileForRead(path, workspace);
            if (!stream.CanSeek) return new { available = false };
            var length = stream.Length;
            var count = (int)Math.Min(length, 8192);
            stream.Seek(length - count, SeekOrigin.Begin);
            var bytes = new byte[count];
            stream.ReadExactly(bytes);
            return new
            {
                available = true,
                bytes = length,
                truncated = length > count,
                text_encoding = "utf8_replacement",
                // JSONB cannot represent U+0000. This is a bounded text observation,
                // not a binary copy; retain original byte counts and disclose decoding.
                // At most 8192 source bytes become at most 24576 UTF-8 text bytes
                // before JSON escaping; learner admission also bounds the full packet.
                tail = System.Text.Encoding.UTF8.GetString(bytes).Replace('\0', '\uFFFD')
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new { available = false };
        }
    }
}
