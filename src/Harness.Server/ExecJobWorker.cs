using Npgsql;
using NpgsqlTypes;

internal sealed class ExecJobWorker(
    IConfiguration configuration,
    ExecutionRootResolver executionRoots,
    ExecJobWakeSignal wakeSignal,
    ExecJobCancellationCoordinator cancellationCoordinator,
    DatabaseInitializationReadiness readiness,
    AssistantDeltaBroadcaster deltaBroadcaster,
    IExecRuntime execRuntime,
    ILogger<ExecJobWorker> logger,
    ConversationWakeStore? conversationWakeStore = null,
    ConversationWakeSignal? conversationWakeSignal = null,
    RuntimeRecoveryReadiness? runtimeRecoveryReadiness = null,
    ExecJobSchedulingPolicy? schedulingPolicy = null) : BackgroundService
{
    private readonly ExecJobSchedulingPolicy _scheduling = schedulingPolicy ?? ExecJobSchedulingPolicy.Read(configuration);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    private Guid? observedRuntime;
    private long observedDropped = -1;
    private DateTime nextLifecyclePoll;
    private bool lifecycleUnavailable;
    private DateTime nextEvidencePoll;
    private readonly OwnerRotation _claimRotation = new();
    private readonly OwnerRotation _evidenceRotation = new();
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = new HashSet<Task>();
        using var jobsLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Exception? operationFailure = null;
        try
        {
            await readiness.WaitAsync(stoppingToken);
            // Exactly one hosted scheduler exists (one Recreate replica). Fence
            // old RPC arrivals and join native children before recovering rows.
            var recoveryCutoff = await ReadDatabaseClockAsync(stoppingToken);
            var recovery = await execRuntime.RecoverFileExecutionsAsync(stoppingToken);
            if (!recovery.SettlementConfirmed || recovery.Fence.RuntimeInstanceId == Guid.Empty || recovery.Fence.Generation <= 0)
                throw new InvalidOperationException(recovery.Error ?? "Background runtime recovery did not confirm process settlement.");
            var recoveryBoundary = await InterruptRunningAsync(stoppingToken, recovery, recoveryCutoff);
            runtimeRecoveryReadiness?.MarkJobsRecovered();
            if (runtimeRecoveryReadiness is not null)
                await runtimeRecoveryReadiness.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await ObserveRuntimeAsync(stoppingToken);
                foreach (var completed in active.Where(task => task.IsCompleted).ToArray())
                {
                    // Persistence failures cannot silently discard a durable lease.
                    await completed;
                    active.Remove(completed);
                }
                while (active.Count < _scheduling.TotalConcurrency)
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
                    try { await ExecJobEvidence.BackfillAsync(_connectionString, executionRoots, evidenceDeadline.Token, recoveryBoundary, _evidenceRotation); }
                    catch (Exception exception) when (!stoppingToken.IsCancellationRequested &&
                        exception is NpgsqlException or TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
                    {
                        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Background job evidence capture is unavailable; eligible observations remain pending.");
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
            operationFailure = exception;
        }
        finally
        {
            // A polling or claim failure must stop owned jobs before this service
            // can finish faulting; the host token is not cancelled until it sees that fault.
            // Join every owned job even when a cancellation callback faults.
            await OwnedTaskSettlement.CancelAndJoinAsync(jobsLifetime, active, operationFailure);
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
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Execution runtime lifecycle metadata is unavailable; notices will retry when it recovers.");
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
                if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug("Runtime event acknowledgement failed after durable persistence; the next poll will retry safely.");
            }
        }
    }

    // Reads no table, so it needs no owner.
    private async Task<DateTime> ReadDatabaseClockAsync(CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, token);
        await using var clock = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        return (DateTime)(await clock.ExecuteScalarAsync(token))!;
    }

    // Startup recovery spans every account in any state, one owner's transaction at a time; a failure
    // stops this worker, and the next start repeats it for any owner not reached.
    internal async Task<DateTime> InterruptRunningAsync(CancellationToken token = default,
        ExecFileControlResult? recovery = null, DateTime? cutoff = null)
    {
        var recoveryBoundary = await ReadDatabaseClockAsync(token);
        foreach (var ownerUserId in await AccountDirectory.AllOwnersAsync(_connectionString, token))
            await InterruptRunningForOwnerAsync(ownerUserId, token, recovery, cutoff);
        return recoveryBoundary;
    }

    private async Task InterruptRunningForOwnerAsync(Guid ownerUserId, CancellationToken token,
        ExecFileControlResult? recovery, DateTime? cutoff)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (recovery is { SettlementConfirmed: true } && cutoff is { } boundary)
        {
            await using var settle = new NpgsqlCommand("""
                UPDATE exec_jobs SET process_settled_at=clock_timestamp()
                WHERE owner_user_id=@owner AND started_at<=@cutoff AND process_settled_at IS NULL AND device_id IS NULL;
                """, connection, transaction);
            settle.Parameters.AddWithValue("owner", ownerUserId);
            settle.Parameters.AddWithValue("cutoff", boundary);
            await settle.ExecuteNonQueryAsync(token);
        }
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status = 'interrupted',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = 'Server restarted while this background command was executing; process completion is unknown. Inspect the process and logs before restarting it. No command was replayed.'
            WHERE owner_user_id = @owner AND status = 'running' AND device_id IS NULL
            RETURNING id, owner_user_id, conversation_id, command, status,
                      completed_at, exit_code, error, stdout_bytes, stderr_bytes;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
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
    }

    // One owner's claim. The capacity counts are the shared lanes' occupancy across every owner: the
    // sidecar's ceiling is instance-wide, and LockAsync holds the count and the claim together. Between
    // owners the lock is released, so each owner's claim counts again; the ceiling still holds per claim.
    internal const string ClaimSql = $$"""
            WITH capacity AS (
                SELECT count(*) FILTER (WHERE timeout_seconds<>-1) AS finite,
                       count(*) FILTER (WHERE timeout_seconds=-1) AS service
                FROM exec_jobs WHERE {{ExecJobSchedulingPolicy.OccupiedSql}}
            ), waiting AS MATERIALIZED (
                (SELECT id,owner_user_id,conversation_id,created_at,timeout_seconds
                 FROM exec_jobs WHERE owner_user_id=@owner AND status='queued' AND timeout_seconds<>-1
                 ORDER BY created_at,id LIMIT @queue_limit)
                UNION ALL
                (SELECT id,owner_user_id,conversation_id,created_at,timeout_seconds
                 FROM exec_jobs WHERE owner_user_id=@owner AND status='queued' AND timeout_seconds=-1
                 ORDER BY created_at,id LIMIT @queue_limit)
            ), candidate AS (
                SELECT job.id FROM waiting job JOIN exec_jobs locked ON locked.id=job.id
                CROSS JOIN capacity
                LEFT JOIN LATERAL (
                    SELECT started_at FROM exec_jobs previous
                    WHERE previous.conversation_id=job.conversation_id AND previous.started_at IS NOT NULL
                      AND (previous.timeout_seconds=-1)=(job.timeout_seconds=-1)
                    ORDER BY started_at DESC,id DESC LIMIT 1
                ) conversation_dispatch ON true
                WHERE locked.status='queued'
                  AND ((job.timeout_seconds<>-1 AND capacity.finite<@finite_limit)
                       OR (job.timeout_seconds=-1 AND capacity.service<@service_limit))
                ORDER BY conversation_dispatch.started_at NULLS FIRST,job.created_at,job.id
                FOR UPDATE OF locked SKIP LOCKED LIMIT 1
            )
            UPDATE exec_jobs job SET status = 'running', started_at = clock_timestamp()
            FROM candidate WHERE job.id = candidate.id
            RETURNING job.id, job.owner_user_id, job.agent_id, job.conversation_id, job.command,
                      job.timeout_policy, job.timeout_seconds;
            """;

    // One claim per call: the rotation gives the next free lane to the next owner with a job waiting.
    internal async Task<JobClaim?> ClaimAsync(CancellationToken token = default)
    {
        foreach (var ownerUserId in _claimRotation.Order(await AccountDirectory.ActiveOwnersAsync(_connectionString, token)))
        {
            var claim = await ClaimForOwnerAsync(ownerUserId, token);
            if (claim is null) continue;
            _claimRotation.Served(ownerUserId);
            return claim;
        }
        return null;
    }

    private async Task<JobClaim?> ClaimForOwnerAsync(Guid ownerUserId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await ExecJobSchedulingPolicy.LockAsync(connection, transaction, token);
        await using var command = new NpgsqlCommand(ClaimSql, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("queue_limit", _scheduling.MaxQueued);
        command.Parameters.AddWithValue("finite_limit", _scheduling.FiniteConcurrency);
        command.Parameters.AddWithValue("service_limit", _scheduling.ServiceConcurrency);
        await using var reader = await command.ExecuteReaderAsync(token);
        JobClaim? claim = await reader.ReadAsync(token)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
                reader.GetString(4), reader.GetString(5), reader.GetInt32(6))
            : null;
        await reader.DisposeAsync();
        await transaction.CommitAsync(token);
        if (claim is not null)
        {
            wakeSignal.SignalStarted(claim.Id);
            deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerId, claim.ConversationId);
        }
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
        var dispatched = false;
        var processSettled = false;
        ExecFileFence? fence = null;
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
            // The job's root is resolved when it starts, so a coding job runs in
            // its conversation's worktree under the current mode's policy.
            var root = executionRoots.Prepare(
                await executionRoots.ResolveAsync(claim.OwnerId, claim.AgentId, claim.ConversationId, jobToken));
            workspace = root.ServerPath;
            _ = ExecJobStore.EnsureJobDirectory(workspace, claim.ConversationId, claim.Id);
            fence = execRuntime.FileExecutionFence
                ?? throw new InvalidOperationException("Background execution has no confirmed runtime generation; command was not dispatched.");
            await PersistOutputPathsAsync(
                claim, stdoutRelative, stderrRelative, fence, jobToken);
            dispatched = true;
            var result = await execRuntime.ExecuteBackgroundAsync(
                root.Descriptor,
                claim.Id, fence,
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
            outputMeasured = result.OutputDrainConfirmed;
            if (result.Fence != fence || result.ExecutionId != claim.Id)
                throw new InvalidOperationException("Background result does not match its execution fence; settlement remains unconfirmed.");
            processSettled = result.ProcessSettlementConfirmed;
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
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Background exec job {JobId} failed", claim.Id);
            status = "execution_failed"; error = Bound(exception.Message, 1000);
        }

        if (!dispatched) processSettled = true; // No native request could create a child.
        else if (!processSettled)
        {
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                var proof = await execRuntime.CancelFileExecutionAsync(fence!, claim.Id, cleanupDeadline.Token);
                processSettled = proof.SettlementConfirmed && proof.Fence == fence && proof.ExecutionId == claim.Id;
                if (!processSettled) error = Bound((error ?? "Background command ended.") + " Process settlement is unconfirmed; lease remains held. " + proof.Error, 1000);
                else if (proof.Error is not null) error = Bound((error ?? "Background command ended.") + " Cleanup warning: " + proof.Error, 1000);
            }
            catch (Exception cleanupFailure)
            {
                error = Bound((error ?? "Background command ended.") + " Process cleanup could not be confirmed; lease remains held. " + cleanupFailure.Message, 1000);
            }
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
                processSettled,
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
        ExecFileFence fence,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs
            SET stdout_path=@stdout_path, stderr_path=@stderr_path,
                execution_runtime_instance_id=@instance,execution_runtime_generation=@generation
            WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation
              AND status='running';
            """, connection);
        command.Parameters.AddWithValue("id", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("stdout_path", stdoutRelativePath);
        command.Parameters.AddWithValue("stderr_path", stderrRelativePath);
        command.Parameters.AddWithValue("instance", fence.RuntimeInstanceId);
        command.Parameters.AddWithValue("generation", fence.Generation);
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new OperationCanceledException("Background job is no longer active; no command was dispatched.", token);
        await ownerDb.CommitAsync(token);
        deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerId, claim.ConversationId);
    }

    private async Task RunObservedAsync(JobClaim claim, CancellationToken token)
    {
        try { await RunAsync(claim, token); }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Error))
                logger.LogError(exception, "Background exec worker task for job {JobId} failed unexpectedly", claim.Id);
            throw;
        }
    }

    private async Task CompleteAsync(JobClaim claim, string status, int? exitCode, string? error,
        string stdoutPath, string stderrPath, long stdoutBytes, long stderrBytes, bool outputDrained,
        bool processSettled, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, claim.OwnerId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status=CASE WHEN status='cancelled' THEN status ELSE @status END,
                completed_at=GREATEST(completed_at, clock_timestamp(), started_at),
                exit_code=CASE WHEN status='cancelled' THEN NULL ELSE @exit END,
                error=CASE WHEN status='cancelled' THEN error ELSE @error END,
                stdout_path=@stdout_path, stderr_path=@stderr_path,
                stdout_bytes=@stdout_bytes, stderr_bytes=@stderr_bytes, output_drained=@drained,
                process_settled_at=CASE WHEN @settled THEN COALESCE(process_settled_at,clock_timestamp()) ELSE process_settled_at END
            WHERE id=@id AND owner_user_id=@owner AND status IN ('running', 'cancelled') AND started_at IS NOT NULL
            RETURNING status, completed_at, exit_code, error, stdout_bytes, stderr_bytes;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", claim.Id); command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("owner", claim.OwnerId);
        command.Parameters.AddWithValue("exit", NpgsqlDbType.Integer, (object?)exitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("error", NpgsqlDbType.Text,
            error is null ? DBNull.Value : Bound(error, 1000));
        command.Parameters.AddWithValue("stdout_path", stdoutPath); command.Parameters.AddWithValue("stderr_path", stderrPath);
        command.Parameters.AddWithValue("stdout_bytes", stdoutBytes); command.Parameters.AddWithValue("stderr_bytes", stderrBytes);
        command.Parameters.AddWithValue("drained", outputDrained);
        command.Parameters.AddWithValue("settled", processSettled);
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
            try { await ExecJobEvidence.CaptureAsync(_connectionString, executionRoots, claim.OwnerId, claim.Id, outputDrained, evidenceDeadline.Token); }
            catch (Exception exception) when (!token.IsCancellationRequested &&
                exception is NpgsqlException or TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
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
