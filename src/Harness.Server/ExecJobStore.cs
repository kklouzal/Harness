using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

internal sealed class ExecJobStore(
    IConfiguration configuration,
    ExecutionRootResolver executionRoots,
    ExecJobWakeSignal wakeSignal,
    AssistantDeltaBroadcaster deltaBroadcaster,
    ExecJobCancellationCoordinator cancellationCoordinator,
    ConversationWakeStore? conversationWakeStore = null,
    ConversationWakeSignal? conversationWakeSignal = null,
    ExecJobSchedulingPolicy? schedulingPolicy = null,
    IOwnerRuntimes? ownerRuntimes = null)
{
    internal const int TailBytes = 32_768;
    internal const string JobNotFoundError =
        "Background exec job was not found in this conversation. exec_history lists its job IDs; do not guess one.";
    /// <summary><see cref="JobNotFoundError"/>, and in a branch why a job of its history is not found.</summary>
    internal async Task<string> JobNotFoundAsync(Guid ownerId, Guid conversationId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerId, token);
        return await ConversationBranchNote.IsBranchAsync(ownerDb.Connection, ownerDb.Transaction, ownerId, conversationId, token)
            ? $"{JobNotFoundError} {ConversationBranchNote.Unknown}" : JobNotFoundError;
    }

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    private readonly ExecJobSchedulingPolicy _scheduling = schedulingPolicy ?? ExecJobSchedulingPolicy.Read(configuration);

    // Resolve authority without moving the job or its output files. Delegation
    // adds access only within the parent's current durable execution scope.
    internal async Task<Guid?> ResolveAccessibleConversationAsync(
        RunWorker.RunClaim claim, Guid jobId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT job.conversation_id FROM exec_jobs job
            WHERE job.id=@job AND job.owner_user_id=@owner
              AND (job.conversation_id=@conversation OR EXISTS (
                SELECT 1 FROM subagent_tasks child JOIN runs parent
                    ON parent.id=@parent_run AND parent.owner_user_id=@owner
                    AND parent.conversation_id=@conversation
                    AND parent.execution_scope_id=child.parent_execution_scope_id
                WHERE child.owner_user_id=job.owner_user_id
                    AND child.parent_conversation_id=@conversation
                    AND child.child_conversation_id=job.conversation_id));
            """, connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("parent_run", claim.Id);
        return await command.ExecuteScalarAsync(token) is Guid conversation ? conversation : null;
    }

    internal async Task<Guid> EnqueueAsync(
        RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId, string command,
        string timeoutPolicy, int timeoutSeconds, bool steerOnComplete, bool yields,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await ExecJobSchedulingPolicy.LockAsync(connection, transaction, token);
        var capacity = await _scheduling.ReadCapacityAsync(connection, transaction, claim.OwnerUserId, token);
        if (_scheduling.AdmissionFailure(capacity, timeoutSeconds) is { } reason)
            throw new ExecJobAdmissionException(reason, capacity);
        // One that the turn ends to wait for stands as one that moved while the turn waited for it (exec_jobs.moved): its notice
        // carries the result and always wakes the conversation, and the call shows how its job stands.
        var id = yields ? toolExecutionId : Guid.NewGuid();
        await using var insert = new NpgsqlCommand("""
            INSERT INTO exec_jobs (
                id, owner_user_id, agent_id, conversation_id, originating_run_id,
                tool_execution_id, command, timeout_policy, timeout_seconds,
                steer_on_complete, moved, yielded, status)
            VALUES (@id, @owner, @agent, @conversation, @run, @tool, @command,
                    @timeout_policy, @timeout, @steer_on_complete, @yields, @yields, 'queued');
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("owner", claim.OwnerUserId);
        insert.Parameters.AddWithValue("agent", agentId);
        insert.Parameters.AddWithValue("conversation", claim.ConversationId);
        insert.Parameters.AddWithValue("run", claim.Id);
        insert.Parameters.AddWithValue("tool", toolExecutionId);
        insert.Parameters.AddWithValue("command", command);
        insert.Parameters.AddWithValue("timeout_policy", timeoutPolicy);
        insert.Parameters.AddWithValue("timeout", timeoutSeconds);
        insert.Parameters.AddWithValue("steer_on_complete", steerOnComplete);
        insert.Parameters.AddWithValue("yields", yields);
        await insert.ExecuteNonQueryAsync(token);
        return id;
    }

    internal async Task<CancelResult> CancelAsync(
        Guid ownerId, Guid conversationId, Guid jobId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        CancelResult? result = null;
        MovedCommandNotice? moved = null;
        await using (var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status='cancelled',
                completed_at=GREATEST(clock_timestamp(), COALESCE(started_at, created_at)),
                error=CASE status WHEN 'queued' THEN 'Background command was cancelled before execution.'
                                      ELSE 'Background command was cancelled.' END
            WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner
              AND status IN ('queued', 'running')
            RETURNING id, command, status, created_at, started_at, completed_at, exit_code, error,
                      stdout_bytes, stderr_bytes, stdout_path, stderr_path, timeout_seconds, process_settled_at, moved;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", ownerId);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
            {
                result = ReadCancelResult(reader);
                // Without its output, which the worker adds once the command has ended.
                if (reader.GetBoolean(14)) moved = new();
            }
        }
        if (result is not null)
        {
            // Keep acknowledgement and metadata in the same transaction; do not
            // add a fallible database read after cancellation has committed.
            result = result with { Capacity = await _scheduling.ReadCapacityAsync(connection, transaction, ownerId, token) };
            if (conversationWakeStore is not null)
            {
                await conversationWakeStore.EnqueueExecCompletionAsync(
                    connection,
                    transaction,
                    result.JobId,
                    ownerId,
                    conversationId,
                    result.Command!,
                    result.Status,
                    result.CompletedAt!.Value,
                    result.ExitCode,
                    result.Error,
                    result.StdoutBytes,
                    result.StderrBytes,
                    token,
                    moved);
            }
            // Signal while the UPDATE still holds its row lock. This prevents a naturally
            // exiting worker from unregistering between durable cancellation and the signal.
            if (result.StartedAt is not null) cancellationCoordinator.Cancel(jobId);
            await transaction.CommitAsync(token);
            wakeSignal.SignalCompleted(jobId);
            wakeSignal.Signal();
            conversationWakeSignal?.Signal();
            deltaBroadcaster.NotifyDurableStateChanged(ownerId, conversationId);
            return result;
        }

        await using var existing = new NpgsqlCommand("""
            SELECT status FROM exec_jobs
            WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner;
            """, connection, transaction);
        existing.Parameters.AddWithValue("id", jobId);
        existing.Parameters.AddWithValue("conversation", conversationId);
        existing.Parameters.AddWithValue("owner", ownerId);
        var status = await existing.ExecuteScalarAsync(token);
        await transaction.CommitAsync(token);
        return status is null
            ? new(jobId, Found: false, Cancelled: false, Status: "not_found")
            : new(jobId, Found: true, Cancelled: false, Status: (string)status);
    }

    private static CancelResult ReadCancelResult(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), Found: true, Cancelled: true, reader.GetString(2),
        reader.GetString(1), reader.GetDateTime(3),
        reader.IsDBNull(4) ? null : reader.GetDateTime(4),
        reader.IsDBNull(5) ? null : reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetInt64(8), reader.GetInt64(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11), reader.GetInt32(12),
        reader.IsDBNull(13) ? null : reader.GetDateTime(13));

    internal void NotifyQueued(Guid ownerId, Guid conversationId)
    {
        wakeSignal.Signal();
        deltaBroadcaster.NotifyDurableStateChanged(ownerId, conversationId);
    }

    internal async Task<object> QueuedProviderPayloadAsync(
        Guid ownerId, Guid jobId, int timeoutSeconds, bool steerOnComplete, bool yields,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var capacity = await _scheduling.ReadCapacityAsync(connection, transaction, ownerId, token);
        var payload = new Dictionary<string, object?>
        {
            ["status"] = "queued",
            ["background"] = true,
            ["job_id"] = jobId,
            ["steer_on_complete"] = steerOnComplete,
            ["scheduling"] = ExecJobSchedulingPolicy.Describe("queued", false, timeoutSeconds, capacity).ProviderPayload()
        };
        if (yields) payload["message"] = BackgroundStart.TurnEnds;
        return payload;
    }

    internal async Task<object> GetProviderPayloadAsync(
        Guid ownerId,
        Guid conversationId,
        Guid jobId,
        CancellationToken token,
        TimeSpan waitTimeout = default,
        int tailBytes = TailBytes,
        bool waitForStart = false) =>
        (await GetProviderPayloadReadAsync(
            ownerId, conversationId, jobId, token, waitTimeout, tailBytes, waitForStart)).Payload;

    internal async Task<ProviderPayloadRead> GetProviderPayloadReadAsync(
        Guid ownerId,
        Guid conversationId,
        Guid jobId,
        CancellationToken token,
        TimeSpan waitTimeout = default,
        int tailBytes = TailBytes,
        bool waitForStart = false)
    {
        if (waitTimeout < TimeSpan.Zero
            || waitTimeout > TimeSpan.FromSeconds(ExecStatusTool.MaxWaitSeconds))
            throw new ArgumentOutOfRangeException(nameof(waitTimeout));
        if (tailBytes is < 0 or > TailBytes)
            throw new ArgumentOutOfRangeException(nameof(tailBytes));

        var current = await ReadProviderPayloadAsync(
            ownerId, conversationId, jobId, tailBytes, token);
        if (waitTimeout == TimeSpan.Zero || !ShouldWait(current.Status, waitForStart)) return current;

        // Register between two reads so completion cannot be lost in the read/register race.
        // SignalCompleted runs only after the terminal database update is visible.
        using var registration = waitForStart ? wakeSignal.RegisterStarted(jobId) : wakeSignal.RegisterCompletion(jobId);
        current = await ReadProviderPayloadAsync(
            ownerId, conversationId, jobId, tailBytes, token);
        if (!ShouldWait(current.Status, waitForStart)) return current;
        try
        {
            await registration.Completion.WaitAsync(waitTimeout, token);
        }
        catch (TimeoutException)
        {
            // A deadline is an ordinary status read, not a failed tool call.
        }
        return await ReadProviderPayloadAsync(
            ownerId, conversationId, jobId, tailBytes, token);
    }

    private async Task<ProviderPayloadRead> ReadProviderPayloadAsync(
        Guid ownerId, Guid conversationId, Guid jobId, int tailBytes,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerId, token);
        var connection = ownerDb.Connection;
        var capacity = await _scheduling.ReadCapacityAsync(connection, null, ownerId, token);
        await using var command = new NpgsqlCommand("""
            SELECT id, command, status, created_at, started_at, completed_at, exit_code, error,
                   stdout_bytes, stderr_bytes, stdout_path, stderr_path, agent_id,
                   steer_on_complete, timeout_seconds, process_settled_at
            FROM exec_jobs job
            WHERE id = @id AND owner_user_id = @owner AND conversation_id = @conversation;
            """, connection);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
        {
            var error = await JobNotFoundAsync(ownerId, conversationId, token);
            return new(new { error }, null, error);
        }
        var stdoutPath = VisibleOutputPath(
            conversationId, jobId, reader.IsDBNull(10) ? null : reader.GetString(10), "stdout.log");
        var stderrPath = VisibleOutputPath(
            conversationId, jobId, reader.IsDBNull(11) ? null : reader.GetString(11), "stderr.log");
        // Status observation must not recreate/repair a removed workspace and
        // make an unavailable log look like a valid empty output.
        var agentWorkspace = (await executionRoots.ResolveAsync(ownerId, reader.GetGuid(12), conversationId, token)).ServerPath;
        var stdoutTail = ReadTail(
            agentWorkspace, conversationId, jobId, stdoutPath, "stdout.log", tailBytes);
        var stderrTail = ReadTail(
            agentWorkspace, conversationId, jobId, stderrPath, "stderr.log", tailBytes);
        var stdoutBytes = Math.Max(reader.GetInt64(8), stdoutTail.Bytes);
        var stderrBytes = Math.Max(reader.GetInt64(9), stderrTail.Bytes);
        var status = reader.GetString(2);
        return new(ForModel(new
        {
            job_id = reader.GetGuid(0),
            command = reader.GetString(1),
            status,
            created_at = reader.GetDateTime(3),
            started_at = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
            completed_at = reader.IsDBNull(5) ? (DateTime?)null : reader.GetDateTime(5),
            exit_code = reader.IsDBNull(6) ? (int?)null : reader.GetInt32(6),
            error = reader.IsDBNull(7) ? null : reader.GetString(7),
            stdout_bytes = stdoutBytes,
            stderr_bytes = stderrBytes,
            stdout_tail = stdoutTail.Text,
            stderr_tail = stderrTail.Text,
            stdout_tail_available = stdoutTail.Available,
            stderr_tail_available = stderrTail.Available,
            stdout_tail_error = stdoutTail.Error,
            stderr_tail_error = stderrTail.Error,
            stdout_truncated = stdoutBytes > tailBytes,
            stderr_truncated = stderrBytes > tailBytes,
            stdout_path = stdoutPath,
            stderr_path = stderrPath,
            steer_on_complete = reader.GetBoolean(13),
            scheduling = ExecJobSchedulingPolicy.Describe(status, !reader.IsDBNull(4), reader.GetInt32(14), capacity, !reader.IsDBNull(15)).ProviderPayload()
        }), status);
    }

    private static bool IsActive(string? status) => status is "queued" or "running";
    private static bool ShouldWait(string? status, bool waitForStart) => waitForStart ? status == "queued" : IsActive(status);

    internal async Task<ExecJobSchedulingPolicy.Capacity> ReadCapacityAsync(Guid ownerId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerId, token);
        var connection = ownerDb.Connection;
        return await _scheduling.ReadCapacityAsync(connection, null, ownerId, token);
    }

    internal async Task<SettlementResult> SettleAsync(Guid ownerId, Guid conversationId, Guid jobId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerId, token);
        var connection = ownerDb.Connection;
        ExecFileFence? fence;
        await using (var read = new NpgsqlCommand("""
            SELECT status,started_at,process_settled_at,execution_runtime_instance_id,execution_runtime_generation
            FROM exec_jobs WHERE id=@job AND owner_user_id=@owner AND conversation_id=@conversation;
            """, connection))
        {
            read.Parameters.AddWithValue("job", jobId);
            read.Parameters.AddWithValue("owner", ownerId);
            read.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return new(false, false, "Job not found.");
            if (reader.GetString(0) is "queued" or "running") return new(true, false, "Cancel an active job before requesting settlement recovery.");
            if (reader.IsDBNull(1) || !reader.IsDBNull(2)) return new(true, true, null);
            fence = reader.IsDBNull(3) || reader.IsDBNull(4) ? null : new(reader.GetGuid(3), reader.GetInt64(4));
        }
        // Asks only a runtime already running. A stopped generation's rows settle when its end is proved, never by starting a Pod.
        if (fence is null || ownerRuntimes?.TryRunning(ownerId) is not { } execRuntime)
            return new(true, false, "Harness cannot confirm yet that this command's processes stopped: the execution environment that ran it is not running, or no longer holds its record. They are confirmed when that environment starts again or its end is proven. No command was replayed.");
        ExecFileControlResult proof;
        try { proof = await execRuntime.CancelFileExecutionAsync(fence, jobId, token); }
        catch (JsonException)
        { return new(true, false, "The runtime returned invalid process-settlement metadata; the durable lease was not released."); }
        // TimeoutException: the reply deadline (ExecRuntimeClient.FileControlResponseTimeout) passed, which proves nothing either way.
        // Nor does a request cancelled because the environment's connection was dropped.
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or TimeoutException
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        { return new(true, false, "Authenticated runtime cleanup is unavailable or unconfirmed; the durable lease was not released."); }
        if (!proof.SettlementConfirmed || proof.Fence != fence || proof.ExecutionId != jobId)
            return new(true, false, proof.Error ?? "Matching process settlement remains unconfirmed; lease is held.");
        await using var update = new NpgsqlCommand("""
            UPDATE exec_jobs SET process_settled_at=clock_timestamp()
            WHERE id=@job AND owner_user_id=@owner AND conversation_id=@conversation
              AND status NOT IN ('queued','running') AND process_settled_at IS NULL
              AND execution_runtime_instance_id=@instance AND execution_runtime_generation=@generation;
            """, connection);
        update.Parameters.AddWithValue("job", jobId);
        update.Parameters.AddWithValue("owner", ownerId);
        update.Parameters.AddWithValue("conversation", conversationId);
        update.Parameters.AddWithValue("instance", fence.RuntimeInstanceId);
        update.Parameters.AddWithValue("generation", fence.Generation);
        if (await update.ExecuteNonQueryAsync(token) != 1)
        {
            await using var verify = new NpgsqlCommand("""
                SELECT process_settled_at,execution_runtime_instance_id,execution_runtime_generation
                FROM exec_jobs WHERE id=@job AND owner_user_id=@owner AND conversation_id=@conversation;
                """, connection);
            verify.Parameters.AddWithValue("job", jobId);
            verify.Parameters.AddWithValue("owner", ownerId);
            verify.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await verify.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return new(false, true, "Process cleanup was confirmed, but the job record no longer exists.");
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2)
                || reader.GetGuid(1) != fence.RuntimeInstanceId || reader.GetInt64(2) != fence.Generation)
                return new(true, false, "Process cleanup was confirmed for the original fence, but the durable job fence changed; no replacement lease was released.");
        }
        // Before the signals: the scheduler and the clients read this row again at once.
        await ownerDb.CommitAsync(token);
        wakeSignal.Signal();
        deltaBroadcaster.NotifyDurableStateChanged(ownerId, conversationId);
        return new(true, true, null);
    }

    internal sealed record SettlementResult(bool Found, bool Confirmed, string? Error);

    internal async Task<object> ListProviderPayloadAsync(
        Guid ownerId,
        Guid conversationId,
        ExecHistoryTool.Arguments arguments,
        CancellationToken token,
        RunWorker.RunClaim? parentClaim = null)
    {
        if (parentClaim is not null && (parentClaim.OwnerUserId != ownerId || parentClaim.ConversationId != conversationId))
            throw new ArgumentException("The parent claim must match the requested job owner and conversation.", nameof(parentClaim));
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerId, token);
        var connection = ownerDb.Connection;
        var capacity = await _scheduling.ReadCapacityAsync(connection, null, ownerId, token);
        await using var command = new NpgsqlCommand($$"""
            SELECT id, status, created_at, started_at, completed_at, exit_code,
                   stdout_bytes, stderr_bytes, stdout_path, stderr_path,
                   steer_on_complete, error,
                   EXISTS (SELECT 1 FROM conversation_wakes wake
                    WHERE wake.kind='exec_job' AND wake.source_id=job.id
                      AND wake.owner_user_id=job.owner_user_id AND wake.delivered_at IS NULL
                      AND {{ConversationWakeStore.UnsuppressedWakeSql}}),
                   job.conversation_id, timeout_seconds, process_settled_at
            FROM exec_jobs job
            WHERE owner_user_id = @owner AND (conversation_id = @conversation OR EXISTS (
                SELECT 1 FROM subagent_tasks child JOIN runs parent
                    ON parent.id=@parent_run AND parent.owner_user_id=@owner
                    AND parent.conversation_id=@conversation
                    AND parent.execution_scope_id=child.parent_execution_scope_id
                WHERE child.owner_user_id=job.owner_user_id
                    AND child.parent_conversation_id=@conversation
                    AND child.child_conversation_id=job.conversation_id
                    -- A subagent created in a rewound turn is not this transcript's (as subagent status).
                    AND EXISTS (SELECT 1 FROM team_members member JOIN tool_executions creation ON creation.id=member.creation_tool_id
                        WHERE member.id=child.member_id
                        AND {{TranscriptVisibility.ToolSql("creation")}})))
              AND {{TranscriptVisibility.ExecJobSql("job")}}
              AND (@since IS NULL OR created_at >= @since)
              AND (@status IS NULL OR status = @status)
              AND (@contains IS NULL OR position(@contains in command) > 0)
              AND (NOT @nonzero_exit OR exit_code <> 0)
            ORDER BY created_at DESC, id DESC
            LIMIT @limit;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.Add("parent_run", NpgsqlDbType.Uuid).Value = (object?)parentClaim?.Id ?? DBNull.Value;
        command.Parameters.Add("since", NpgsqlDbType.TimestampTz).Value =
            arguments.Since is null ? DBNull.Value : arguments.Since.Value.UtcDateTime;
        command.Parameters.Add("status", NpgsqlDbType.Text).Value =
            (object?)arguments.Status ?? DBNull.Value;
        command.Parameters.Add("contains", NpgsqlDbType.Text).Value =
            (object?)arguments.Contains ?? DBNull.Value;
        command.Parameters.AddWithValue("nonzero_exit", arguments.NonzeroExit);
        command.Parameters.AddWithValue("limit", arguments.Limit);
        var jobs = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var id = reader.GetGuid(0);
            jobs.Add(ForModel(new
            {
                job_id = id,
                status = reader.GetString(1),
                created_at = reader.GetDateTime(2),
                started_at = reader.IsDBNull(3) ? (DateTime?)null : reader.GetDateTime(3),
                completed_at = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
                exit_code = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5),
                // Counted when the job ends; until then a zero would say that it wrote nothing.
                stdout_bytes = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(6),
                stderr_bytes = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(7),
                stdout_path = VisibleOutputPath(
                    reader.GetGuid(13), id, reader.IsDBNull(8) ? null : reader.GetString(8), "stdout.log"),
                stderr_path = VisibleOutputPath(
                    reader.GetGuid(13), id, reader.IsDBNull(9) ? null : reader.GetString(9), "stderr.log"),
                steer_on_complete = reader.GetBoolean(10),
                error = reader.IsDBNull(11) ? null : reader.GetString(11),
                scheduling = ExecJobSchedulingPolicy.Describe(reader.GetString(1), !reader.IsDBNull(3), reader.GetInt32(14), capacity, !reader.IsDBNull(15)).ProviderPayload(),
                // Ended, and this conversation has not been told yet: the notice still comes on its own.
                completion_notice = reader.GetBoolean(12) ? "pending" : null
            }));
        }
        return new { jobs };
    }

    /// <summary>
    /// The model's copy of a job: every fact about this job, without the fields that only restate a default. Null
    /// properties go; a tail's availability flag and the steering flag appear only when they are the exception
    /// (unavailable, steering on), and a stream's truncated flag only when true.
    /// </summary>
    internal static JsonObject ForModel(object job)
    {
        var payload = JsonSerializer.SerializeToNode(job, ModelInputJson.Options)!.AsObject();
        foreach (var stream in new[] { "stdout", "stderr" })
        {
            var truncated = payload[stream + "_truncated"]?.GetValue<bool>() == true;
            var available = payload[stream + "_tail_available"]?.GetValue<bool>() != false;
            if (!truncated) payload.Remove(stream + "_truncated");
            if (available) payload.Remove(stream + "_tail_available");
        }
        if (payload["steer_on_complete"]?.GetValue<bool>() != true) payload.Remove("steer_on_complete");
        foreach (var name in payload.Where(property => property.Value is null).Select(property => property.Key).ToArray())
            payload.Remove(name);
        return payload;
    }

    internal static TailResult ReadTail(
        string agentWorkspace, Guid conversationId, Guid jobId, string? relativePath,
        string fileName, int maximumBytes = TailBytes)
    {
        if (maximumBytes is < 0 or > TailBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (relativePath is null) return new("", false, 0, Available: false);
        try
        {
            if (VisibleOutputPath(conversationId, jobId, relativePath, fileName) is null)
                return new("", false, 0, Available: false,
                    Error: "Tracked output path does not match this job; no output was read.");
            using var stream = WorkspaceFileSystem.OpenFileForRead(relativePath, agentWorkspace);
            var length = stream.Length;
            var truncated = length > maximumBytes;
            stream.Seek(Math.Max(0, length - maximumBytes), SeekOrigin.Begin);
            var bytes = new byte[Math.Min(length, maximumBytes)];
            stream.ReadExactly(bytes);
            return new(DecodeUtf8Tail(bytes), truncated, length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new("", false, 0, Available: false,
                Error: "Output tail could not be read: the log is unreadable or gone (Harness removes it 30 days after the job ended). No empty-output conclusion is valid.");
        }
    }

    internal static string JobOutputPath(Guid conversationId, Guid jobId, string fileName) =>
        $"{JobOutputDirectory(conversationId, jobId)}/{fileName}";

    internal static string JobOutputDirectory(Guid conversationId, Guid jobId) => $".harness/exec-jobs/{conversationId:D}/{jobId:D}";

    internal sealed record ProviderPayloadRead(object Payload, string? Status, string? NotFound = null)
    {
        internal bool ObservedTerminal => Status is not null && !IsActive(Status);
    }

    internal static string? VisibleOutputPath(
        Guid conversationId, Guid jobId, string? storedPath, string fileName)
    {
        var expected = JobOutputPath(conversationId, jobId, fileName);
        return string.Equals(storedPath, expected, StringComparison.Ordinal) ? expected : null;
    }

    internal static string EnsureJobDirectory(string agentWorkspace, Guid conversationId, Guid jobId)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(agentWorkspace));
        var relative = Path.GetDirectoryName(JobOutputPath(
            conversationId, jobId, "stdout.log"))!;
        using var directory = WorkspaceFileSystem.OpenDirectory(
            root, relative, create: true);
        return Path.Combine(root, relative);
    }

    private static string DecodeUtf8Tail(ReadOnlySpan<byte> bytes)
    {
        // A bounded tail can begin or end inside a multibyte scalar, and command
        // output can contain malformed bytes. Dropping invalid boundary/interior
        // bytes guarantees valid UTF-8 without ever expanding past TailBytes.
        var encoding = Encoding.GetEncoding(
            Encoding.UTF8.CodePage,
            EncoderFallback.ExceptionFallback,
            new DecoderReplacementFallback(""));
        return encoding.GetString(bytes);
    }

    internal sealed record TailResult(string Text, bool Truncated, long Bytes, bool Available = true, string? Error = null);

    internal sealed record CancelResult(
        Guid JobId,
        bool Found,
        bool Cancelled,
        string Status,
        string? Command = null,
        DateTime? CreatedAt = null,
        DateTime? StartedAt = null,
        DateTime? CompletedAt = null,
        int? ExitCode = null,
        string? Error = null,
        long StdoutBytes = 0,
        long StderrBytes = 0,
        string? StdoutPath = null,
        string? StderrPath = null,
        int? TimeoutSeconds = null,
        DateTime? ProcessSettledAt = null,
        ExecJobSchedulingPolicy.Capacity? Capacity = null);
}
