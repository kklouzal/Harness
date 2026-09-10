using Npgsql;
using NpgsqlTypes;

internal sealed class ExecJobWorker(
    IConfiguration configuration,
    WorkspaceSettings workspaceSettings,
    ExecJobWakeSignal wakeSignal,
    ExecJobCancellationCoordinator cancellationCoordinator,
    DatabaseInitializationReadiness readiness,
    AssistantDeltaBroadcaster deltaBroadcaster,
    IExecRuntime execRuntime,
    ILogger<ExecJobWorker> logger,
    ConversationWakeStore? conversationWakeStore = null,
    ConversationWakeSignal? conversationWakeSignal = null,
    RuntimeRecoveryReadiness? runtimeRecoveryReadiness = null) : BackgroundService
{
    internal const int MaxConcurrency = 2;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    private Guid? observedRuntime;
    private long observedDropped = -1;
    private DateTime nextLifecyclePoll;
    private bool lifecycleUnavailable;
    private DateTime nextEvidencePoll;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = new HashSet<Task>();
        using var jobsLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            await readiness.WaitAsync(stoppingToken);
            var recoveryBoundary = await InterruptRunningAsync(stoppingToken);
            runtimeRecoveryReadiness?.MarkJobsRecovered();
            while (!stoppingToken.IsCancellationRequested)
            {
                await ObserveRuntimeAsync(stoppingToken);
                active.RemoveWhere(task => task.IsCompleted);
                while (active.Count < MaxConcurrency)
                {
                    var claim = await ClaimAsync(stoppingToken);
                    if (claim is null) break;
                    active.Add(RunObservedAsync(claim, jobsLifetime.Token));
                }
                if (active.Count == 0 && DateTime.UtcNow >= nextEvidencePoll)
                {
                    nextEvidencePoll = DateTime.UtcNow.AddSeconds(30);
                    using var evidenceDeadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    evidenceDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                    try { await ExecJobEvidence.BackfillAsync(_connectionString, workspaceSettings, evidenceDeadline.Token, recoveryBoundary); }
                    catch (Exception exception) when (!stoppingToken.IsCancellationRequested &&
                        exception is NpgsqlException or TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning("Background job evidence capture is unavailable; eligible observations remain pending.");
                    }
                }
                if (active.Count == 0) await wakeSignal.WaitAsync(PollInterval, stoppingToken);
                else await Task.WhenAny(active.Append(Task.Delay(PollInterval, stoppingToken)));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            runtimeRecoveryReadiness?.MarkFailed(exception);
            throw;
        }
        finally
        {
            // A polling or claim failure must stop owned jobs before this service
            // can finish faulting; the host token is not cancelled until it sees that fault.
            await jobsLifetime.CancelAsync();
            await Task.WhenAll(active);
        }
    }

    internal async Task ObserveRuntimeAsync(CancellationToken token)
    {
        if (conversationWakeStore is null || DateTime.UtcNow < nextLifecyclePoll) return;
        nextLifecyclePoll = DateTime.UtcNow.AddSeconds(5);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        RuntimeLifecycleSnapshot? snapshot;
        try { snapshot = await execRuntime.GetLifecycleAsync(deadline.Token); }
        catch (Exception exception) when (!token.IsCancellationRequested &&
            (exception is HttpRequestException or IOException or System.Text.Json.JsonException
                or UnauthorizedAccessException or OperationCanceledException))
        {
            if (!lifecycleUnavailable)
                logger.LogWarning("Execution runtime lifecycle metadata is unavailable; notices will retry when it recovers.");
            lifecycleUnavailable = true;
            return;
        }
        if (snapshot is null) return;
        lifecycleUnavailable = false;
        if (observedRuntime != snapshot.Runtime.InstanceId || observedDropped != snapshot.DroppedOldest)
        {
            await conversationWakeStore.EnqueueRuntimeBootAsync(snapshot.Runtime, snapshot.DroppedOldest, token);
            observedRuntime = snapshot.Runtime.InstanceId;
            observedDropped = snapshot.DroppedOldest;
        }
        await conversationWakeStore.EnqueueRuntimeEventsAsync(snapshot.Events, token);
        if (snapshot.Events.Length > 0)
        {
            // Each event is committed before ack. A failed ack is safe to repeat:
            // the existing wake unique key prevents duplicate conversation delivery.
            using var ackDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            ackDeadline.CancelAfter(TimeSpan.FromSeconds(1));
            try { await execRuntime.AcknowledgeLifecycleAsync(snapshot.Runtime.InstanceId, snapshot.Events[^1].Sequence, ackDeadline.Token); }
            catch (Exception exception) when (!token.IsCancellationRequested &&
                exception is HttpRequestException or IOException or OperationCanceledException)
            {
                logger.LogDebug("Runtime event acknowledgement failed after durable persistence; the next poll will retry safely.");
            }
        }
    }

    internal async Task<DateTime> InterruptRunningAsync(CancellationToken token = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var clock = new NpgsqlCommand("SELECT clock_timestamp()", connection, transaction);
        var recoveryBoundary = (DateTime)(await clock.ExecuteScalarAsync(token))!;
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status = 'interrupted',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = 'Server restarted while this background command was executing; process completion is unknown. Inspect the process and logs before restarting it. No command was replayed.'
            WHERE status = 'running'
            RETURNING id, owner_user_id, conversation_id, command, status,
                      completed_at, exit_code, error, stdout_bytes, stderr_bytes;
            """, connection, transaction);
        var interrupted = new List<CompletedJob>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            interrupted.Add(new(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                reader.GetString(3), reader.GetString(4), reader.GetDateTime(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetInt64(8), reader.GetInt64(9)));
        }
        await reader.DisposeAsync();
        if (conversationWakeStore is not null)
        {
            foreach (var job in interrupted)
            {
                await conversationWakeStore.EnqueueExecCompletionAsync(
                    connection, transaction, job.Id, job.OwnerUserId, job.ConversationId,
                    job.Command, job.Status, job.CompletedAt, job.ExitCode, job.Error,
                    job.StdoutBytes, job.StderrBytes, token);
            }
        }
        await transaction.CommitAsync(token);
        foreach (var job in interrupted)
        {
            wakeSignal.SignalCompleted(job.Id);
            deltaBroadcaster.NotifyDurableStateChanged(
                job.OwnerUserId, job.ConversationId);
        }
        if (interrupted.Count > 0) conversationWakeSignal?.Signal();
        return recoveryBoundary;
    }

    internal async Task<JobClaim?> ClaimAsync(CancellationToken token = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("""
            WITH candidate AS (
                SELECT id FROM exec_jobs WHERE status = 'queued'
                ORDER BY created_at, id FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE exec_jobs job SET status = 'running', started_at = clock_timestamp()
            FROM candidate WHERE job.id = candidate.id
            RETURNING job.id, job.owner_user_id, job.agent_id, job.conversation_id, job.command,
                      job.timeout_policy, job.timeout_seconds;
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(token);
        JobClaim? claim = await reader.ReadAsync(token)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
                reader.GetString(4), reader.GetString(5), reader.GetInt32(6))
            : null;
        await reader.DisposeAsync();
        await transaction.CommitAsync(token);
        if (claim is not null) deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerId, claim.ConversationId);
        return claim;
    }

    internal async Task RunAsync(
        JobClaim claim,
        CancellationToken hostToken = default,
        TimeSpan? timeoutOverride = null)
    {
        using var jobCancellation = cancellationCoordinator.Register(claim.Id, hostToken);
        var jobToken = jobCancellation.Token;
        var stdoutRelative = ExecJobStore.JobOutputPath(claim.ConversationId, claim.Id, "stdout.log");
        var stderrRelative = ExecJobStore.JobOutputPath(claim.ConversationId, claim.Id, "stderr.log");
        string? workspace = null;
        long stdoutBytes = 0;
        long stderrBytes = 0;
        var outputMeasured = false;
        string status;
        int? exitCode = null;
        string? error = null;
        TimeSpan appliedTimeout = default;
        var timeoutWasApplied = false;
        try
        {
            int? timeoutSeconds = timeoutOverride is null ? claim.TimeoutSeconds : null;
            var unlimited = timeoutOverride is null && timeoutSeconds == -1;
            appliedTimeout = timeoutOverride ?? (unlimited ? default : TimeSpan.FromSeconds(timeoutSeconds!.Value));
            timeoutWasApplied = !unlimited;
            workspace = workspaceSettings.EnsureAgentWorkspace(claim.AgentId);
            _ = ExecJobStore.EnsureJobDirectory(workspace, claim.ConversationId, claim.Id);
            await PersistOutputPathsAsync(
                claim, stdoutRelative, stderrRelative, jobToken);
            var result = await execRuntime.ExecuteToFilesAsync(
                claim.AgentId,
                ExecTool.WithConversationBrowserSession(
                    claim.Command, claim.ConversationId),
                stdoutRelative,
                stderrRelative,
                timeoutWasApplied ? appliedTimeout : null,
                jobToken);
            status = result.Status;
            exitCode = result.ExitCode;
            error = result.Error;
            stdoutBytes = result.StdoutBytes;
            stderrBytes = result.StderrBytes;
            outputMeasured = true;
        }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested)
        {
            status = "interrupted"; error = "Server stopped while this background command was executing.";
        }
        catch (OperationCanceledException) when (jobToken.IsCancellationRequested)
        {
            status = "cancelled"; error = "Background command was cancelled.";
        }
        catch (HttpRequestException)
        {
            status = "interrupted";
            error = $"Execution runtime connection lost at {DateTimeOffset.UtcNow:O}; command completion is unknown. " +
                "No automatic replay. Inspect the process and logs before explicitly restarting it.";
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Background exec job {JobId} failed", claim.Id);
            status = "execution_failed"; error = Bound(exception.Message, 1000);
        }

        if (!outputMeasured && workspace is not null)
        {
            stdoutBytes = ExecJobStore.ReadTail(
                workspace, claim.ConversationId, claim.Id, stdoutRelative, "stdout.log").Bytes;
            stderrBytes = ExecJobStore.ReadTail(
                workspace, claim.ConversationId, claim.Id, stderrRelative, "stderr.log").Bytes;
        }

        try
        {
            await CompleteAsync(claim, status, exitCode, error, stdoutRelative, stderrRelative,
                stdoutBytes,
                stderrBytes,
                outputMeasured,
                CancellationToken.None);
        }
        finally
        {
            cancellationCoordinator.Complete(claim.Id);
        }
    }

    private async Task PersistOutputPathsAsync(
        JobClaim claim,
        string stdoutRelativePath,
        string stderrRelativePath,
        CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs
            SET stdout_path=@stdout_path, stderr_path=@stderr_path
            WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation
              AND status='running';
            """, connection);
        command.Parameters.AddWithValue("id", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("stdout_path", stdoutRelativePath);
        command.Parameters.AddWithValue("stderr_path", stderrRelativePath);
        if (await command.ExecuteNonQueryAsync(token) == 1)
            deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerId, claim.ConversationId);
    }

    private async Task RunObservedAsync(JobClaim claim, CancellationToken token)
    {
        try { await RunAsync(claim, token); }
        catch (Exception exception)
        {
            logger.LogError(exception, "Background exec worker task for job {JobId} failed unexpectedly", claim.Id);
        }
    }

    private async Task CompleteAsync(JobClaim claim, string status, int? exitCode, string? error,
        string stdoutPath, string stderrPath, long stdoutBytes, long stderrBytes, bool outputDrained, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString); await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status=CASE WHEN status='cancelled' THEN status ELSE @status END,
                completed_at=GREATEST(completed_at, clock_timestamp(), started_at),
                exit_code=CASE WHEN status='cancelled' THEN NULL ELSE @exit END,
                error=CASE WHEN status='cancelled' THEN error ELSE @error END,
                stdout_path=@stdout_path, stderr_path=@stderr_path,
                stdout_bytes=@stdout_bytes, stderr_bytes=@stderr_bytes, output_drained=@drained
            WHERE id=@id AND status IN ('running', 'cancelled') AND started_at IS NOT NULL
            RETURNING status, completed_at, exit_code, error, stdout_bytes, stderr_bytes;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", claim.Id); command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("exit", NpgsqlDbType.Integer, (object?)exitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("error", NpgsqlDbType.Text,
            error is null ? DBNull.Value : Bound(error, 1000));
        command.Parameters.AddWithValue("stdout_path", stdoutPath); command.Parameters.AddWithValue("stderr_path", stderrPath);
        command.Parameters.AddWithValue("stdout_bytes", stdoutBytes); command.Parameters.AddWithValue("stderr_bytes", stderrBytes);
        command.Parameters.AddWithValue("drained", outputDrained);
        CompletedJob? completed = null;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token))
            {
                completed = new(
                    claim.Id, claim.OwnerId, claim.ConversationId, claim.Command,
                    reader.GetString(0), reader.GetDateTime(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt64(4), reader.GetInt64(5));
            }
        }
        if (completed is not null && conversationWakeStore is not null)
        {
            await conversationWakeStore.EnqueueExecCompletionAsync(
                connection, transaction, completed.Id, completed.OwnerUserId,
                completed.ConversationId, completed.Command, completed.Status,
                completed.CompletedAt, completed.ExitCode, completed.Error,
                completed.StdoutBytes, completed.StderrBytes, token);
        }
        await transaction.CommitAsync(token);
        wakeSignal.SignalCompleted(claim.Id);
        if (completed is not null)
        {
            conversationWakeSignal?.Signal();
            using var evidenceDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            evidenceDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            try { await ExecJobEvidence.CaptureAsync(_connectionString, workspaceSettings, claim.Id, outputDrained, evidenceDeadline.Token); }
            catch (Exception exception) when (!token.IsCancellationRequested &&
                exception is NpgsqlException or TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Background job {JobId} completed; its evidence snapshot remains pending.", claim.Id);
            }
        }
        deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerId, claim.ConversationId);
    }

    private static string Bound(string value, int length) => TextBounds.BoundDiagnostic(value, length);
    internal sealed record JobClaim(
        Guid Id, Guid OwnerId, Guid AgentId, Guid ConversationId, string Command,
        string TimeoutPolicy, int TimeoutSeconds);
    private sealed record CompletedJob(
        Guid Id,
        Guid OwnerUserId,
        Guid ConversationId,
        string Command,
        string Status,
        DateTime CompletedAt,
        int? ExitCode,
        string? Error,
        long StdoutBytes,
        long StderrBytes);
}
