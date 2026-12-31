using Npgsql;
using NpgsqlTypes;

internal sealed class ExecJobWorker(
    IConfiguration configuration,
    ExecutionRootResolver executionRoots,
    ExecJobWakeSignal wakeSignal,
    ExecJobCancellationCoordinator cancellationCoordinator,
    DatabaseInitializationReadiness readiness,
    AssistantDeltaBroadcaster deltaBroadcaster,
    IOwnerRuntimes owners,
    ILogger<ExecJobWorker> logger,
    ConversationWakeStore? conversationWakeStore = null,
    ConversationWakeSignal? conversationWakeSignal = null,
    ServerRecoveryReadiness? serverRecoveryReadiness = null,
    ExecJobSchedulingPolicy? schedulingPolicy = null) : BackgroundService
{
    private readonly ExecJobSchedulingPolicy _scheduling = schedulingPolicy ?? ExecJobSchedulingPolicy.Read(configuration);
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    private readonly ExecJobRecovery recovery = new(configuration, wakeSignal, deltaBroadcaster, cancellationCoordinator, conversationWakeStore, conversationWakeSignal);
    private readonly Dictionary<Guid, ObservedRuntime> _observed = [];
    private DateTime nextLifecyclePoll;
    private DateTime nextEvidencePoll;
    private readonly OwnerRotation _claimRotation = new();
    private readonly OwnerRotation _evidenceRotation = new();
    // Commands moved here while they ran (TryAdopt). The list is also the lock of both.
    private readonly List<Task> _adopted = [];
    private CancellationToken? _jobsLifetime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = new HashSet<Task>();
        using var jobsLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Exception? operationFailure = null;
        Task<bool>? woken = null;
        try
        {
            await readiness.WaitAsync(stoppingToken);
            // Exactly one hosted scheduler exists (one Recreate replica), so no job here has a live worker.
            var recoveryBoundary = await ReconcileAtServerStartAsync(stoppingToken);
            serverRecoveryReadiness?.MarkJobsRecovered();
            if (serverRecoveryReadiness is not null)
                await serverRecoveryReadiness.WaitAsync(stoppingToken);
            lock (_adopted) _jobsLifetime = jobsLifetime.Token;
            // Runtime reports keep the interval of this loop. The queue is read when a job can be there: after a signal,
            // while jobs run (their slots become free), and on the slow pass.
            var claimDue = true;
            var claimedAt = 0L;
            while (!stoppingToken.IsCancellationRequested)
            {
                await ObserveRuntimeAsync(stoppingToken);
                TakeAdopted(active, task => task.IsCompleted);
                foreach (var completed in active.Where(task => task.IsCompleted).ToArray())
                {
                    // Persistence failures cannot silently discard a durable lease.
                    await completed;
                    active.Remove(completed);
                }
                var claiming = claimDue || System.Diagnostics.Stopwatch.GetElapsedTime(claimedAt) >= wakeSignal.Idle(TimeSpan.Zero);
                if (claiming) claimedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                while (claiming && active.Count < _scheduling.TotalConcurrency)
                {
                    JobClaim? claim;
                    try { claim = await ClaimAsync(stoppingToken); }
                    catch (Exception exception) when (!stoppingToken.IsCancellationRequested && exception is NpgsqlException or TimeoutException)
                    {
                        // Nothing was claimed (ClaimCommit), so queued jobs stay queued. Ending the worker would stop the server,
                        // every active job and every active run.
                        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Queued background jobs could not be claimed; trying again");
                        break;
                    }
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
                claimDue = active.Count > 0;
                // Kept across passes until it ends: an abandoned wait would take the signal of a job queued later.
                woken ??= wakeSignal.WaitAsync(PollInterval, stoppingToken);
                await Task.WhenAny(active.Append(woken));
                if (woken.IsCompleted)
                {
                    claimDue |= await woken;
                    woken = null;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            serverRecoveryReadiness?.MarkFailed(exception);
            operationFailure = exception;
        }
        finally
        {
            // A polling or claim failure must stop owned jobs before this service
            // can finish faulting; the host token is not cancelled until it sees that fault.
            // Join every owned job even when a cancellation callback faults.
            lock (_adopted) _jobsLifetime = null;
            TakeAdopted(active, _ => true);
            await OwnedTaskSettlement.CancelAndJoinAsync(jobsLifetime, active, operationFailure);
        }
    }

    // Until they end, adopted jobs stay out of the active ones: they occupy a slot in the database's count, but do not keep
    // this worker from claiming the next job of a free lane.
    private void TakeAdopted(HashSet<Task> active, Func<Task, bool> selected)
    {
        lock (_adopted)
        {
            foreach (var task in _adopted.ToArray())
                if (selected(task) && _adopted.Remove(task)) active.Add(task);
        }
    }

    // Passive: only owners whose runtime is already connected, so this poll never wakes a Pod. A runtime is
    // tenant-side, so its reports are validated against the owner they came from when they are stored.
    internal async Task ObserveRuntimeAsync(CancellationToken token)
    {
        if (conversationWakeStore is null || DateTime.UtcNow < nextLifecyclePoll) return;
        nextLifecyclePoll = DateTime.UtcNow.AddSeconds(5);
        var running = owners.RunningOwners;
        foreach (var gone in _observed.Keys.Except(running).ToArray()) _observed.Remove(gone);
        foreach (var owner in running)
        {
            if (owners.TryRunning(owner) is not { } runtime) continue;
            try { await ObserveOwnerAsync(owner, runtime, token); }
            catch (Exception exception) when (!token.IsCancellationRequested && exception is NpgsqlException or TimeoutException or ObjectDisposedException)
            {
                // A report one Pod can make invalid, or a generation retired mid-poll, is that owner's problem only. Without the
                // database, events stay unacknowledged at the runtime, and storing one twice is harmless.
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Runtime lifecycle report of owner {Owner} could not be stored; it will be retried.", owner);
            }
        }
    }

    private sealed class ObservedRuntime
    {
        internal Guid Instance;
        internal long Dropped = -1;
        internal bool Unavailable;
    }

    private async Task ObserveOwnerAsync(Guid owner, IExecRuntime runtime, CancellationToken token)
    {
        if (!_observed.TryGetValue(owner, out var observed)) _observed[owner] = observed = new();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        RuntimeLifecycleSnapshot? snapshot;
        try { snapshot = await runtime.GetLifecycleAsync(deadline.Token); }
        catch (Exception exception) when (!token.IsCancellationRequested &&
            (exception is HttpRequestException or IOException or System.Text.Json.JsonException
                or UnauthorizedAccessException or OperationCanceledException))
        {
            if (!observed.Unavailable)
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Execution runtime lifecycle metadata is unavailable; notices will retry when it recovers.");
            observed.Unavailable = true;
            return;
        }
        if (snapshot is null) return;
        observed.Unavailable = false;
        if (observed.Instance != snapshot.Runtime.InstanceId || observed.Dropped != snapshot.DroppedOldest)
        {
            await conversationWakeStore!.EnqueueRuntimeBootAsync(owner, snapshot.Runtime, snapshot.DroppedOldest, token);
            observed.Instance = snapshot.Runtime.InstanceId;
            observed.Dropped = snapshot.DroppedOldest;
        }
        await conversationWakeStore!.EnqueueRuntimeEventsAsync(owner, snapshot.Events, token);
        if (snapshot.Events.Length > 0)
        {
            // Each event is committed before ack. A failed ack is safe to repeat:
            // the existing wake unique key prevents duplicate conversation delivery.
            using var ackDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            ackDeadline.CancelAfter(TimeSpan.FromSeconds(1));
            try { await runtime.AcknowledgeLifecycleAsync(snapshot.Runtime.InstanceId, snapshot.Events[^1].Sequence, ackDeadline.Token); }
            catch (Exception exception) when (!token.IsCancellationRequested &&
                exception is HttpRequestException or IOException or OperationCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug("Runtime event acknowledgement failed after durable persistence; the next poll will retry safely.");
            }
        }
    }

    // No job has an executor at server start, so every running row needs settling, and this needs no live
    // runtime. An owner stopped, or a row from before the current generation, has proof its process ended: a
    // generation only starts after the previous one was proved terminated. A row in an owner's live generation
    // is left for that generation's connection or termination (OwnerGenerationRecovery). Every account in any
    // state, one owner's transaction at a time; a failure stops this worker and the next start repeats it.
    internal async Task<DateTime> ReconcileAtServerStartAsync(CancellationToken token = default)
    {
        var boundary = await recovery.ReadDatabaseClockAsync(token);
        foreach (var ownerUserId in await AccountDirectory.AllOwnersAsync(_connectionString, token))
        {
            var runtime = await owners.GetStatusAsync(ownerUserId, token);
            await recovery.SettleOwnerAsync(ownerUserId, new ExecJobSelection.NotInGeneration(runtime.Generation), boundary,
                ExecJobRecovery.ServerRestartedError, token);
        }
        return boundary;
    }

    // One owner's claim. The capacity counts are the shared lanes' occupancy across every owner: the lanes
    // are installation-wide (ExecJobSchedulingPolicy), and LockAsync holds the count and the claim together.
    // Between owners the lock is released, so each owner's claim counts again; the ceiling still holds per claim.
    internal const string ClaimSql = $$"""
            -- Holds the account row until this claim commits, so a disablement sees the job it must cancel (spec 16.3).
            WITH authority AS MATERIALIZED (
                SELECT 1 FROM users WHERE id=@owner AND state='active' FOR KEY SHARE
            ), capacity AS (
                SELECT occupied_finite AS finite, occupied_service AS service FROM harness_exec_capacity()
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
                WHERE locked.status='queued' AND EXISTS (SELECT 1 FROM authority)
                  AND ((job.timeout_seconds<>-1 AND capacity.finite<@finite_limit)
                       OR (job.timeout_seconds=-1 AND capacity.service<@service_limit))
                ORDER BY conversation_dispatch.started_at NULLS FIRST,job.created_at,job.id
                FOR UPDATE OF locked SKIP LOCKED LIMIT 1
            )
            UPDATE exec_jobs job SET status = 'running', started_at = clock_timestamp()
            FROM candidate WHERE job.id = candidate.id
            RETURNING job.id, job.owner_user_id, job.agent_id, job.conversation_id, job.command,
                      job.timeout_policy, job.timeout_seconds,
                      harness_esphome_run_origin(job.originating_run_id,job.owner_user_id), job.moved;
            """;

    // One claim per call: the rotation gives the next free lane to the next owner with a job waiting.
    internal async Task<JobClaim?> ClaimAsync(CancellationToken token = default)
    {
        foreach (var ownerUserId in _claimRotation.Order(await AccountDirectory.OwnersWithQueuedExecJobsAsync(_connectionString, token)))
        {
            JobClaim? claim;
            try { claim = await ClaimForOwnerAsync(ownerUserId, token); }
            catch
            {
                _claimRotation.Served(ownerUserId); // The next pass starts after an owner whose claim fails, not with it.
                throw;
            }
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
        // Prepared: planning the claim costs ten times running it, and PostgreSQL keeps its generic plan.
        await command.PrepareAsync(token);
        JobClaim? claim;
        await using (var reader = await command.ExecuteReaderAsync(token))
            claim = await reader.ReadAsync(token)
                ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
                    reader.GetString(4), reader.GetString(5), reader.GetInt32(6),
                    reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.GetBoolean(8))
                : null;
        if (claim is not null)
        {
            await ClaimCommit.CommitAsync(_connectionString, ownerDb,
                "SELECT started_at IS NOT NULL FROM exec_jobs WHERE id=@id FOR NO KEY UPDATE NOWAIT", claim.Id, token);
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
        await SettleAsync(claim, new(), async dispatch =>
        {
            if (claim.VoiceOriginRunId is { } voiceOrigin &&
                !await VoiceAuthorityCurrentAsync(claim.OwnerId, voiceOrigin, jobToken))
                throw new ExecJobDispatchRevokedException();
            int? timeoutSeconds = timeoutOverride is null ? claim.TimeoutSeconds : null;
            var unlimited = timeoutOverride is null && timeoutSeconds == -1;
            var appliedTimeout = timeoutOverride ?? (unlimited ? default : TimeSpan.FromSeconds(timeoutSeconds!.Value));
            // The job's root is resolved when it starts, so a coding job runs in
            // its conversation's worktree under the current mode's policy.
            var root = executionRoots.Prepare(
                await executionRoots.ResolveAsync(claim.OwnerId, claim.AgentId, claim.ConversationId, jobToken));
            dispatch.Workspace = root.ServerPath;
            _ = ExecJobStore.EnsureJobDirectory(root.ServerPath, claim.ConversationId, claim.Id);
            // This job's own admission: it pins the Pod until the job settles, and may start it.
            dispatch.Lease = await owners.AcquireAsync(claim.OwnerId, OwnerRuntimePurpose.Job, jobToken);
            var fence = dispatch.Lease.Runtime.FileExecutionFence
                ?? throw new InvalidOperationException("Background execution has no confirmed runtime generation; command was not dispatched.");
            if (!await PersistOutputPathsAsync(claim, claim.StdoutPath, claim.StderrPath, fence, dispatch.Lease.Generation, jobToken))
                throw new ExecJobDispatchRevokedException();
            dispatch.Fence = fence;
            return await dispatch.Lease.Runtime.ExecuteBackgroundAsync(
                root.Descriptor,
                claim.Id, fence,
                ExecTool.WithConversationBrowserSession(
                    claim.Command, claim.ConversationId),
                claim.StdoutPath,
                claim.StderrPath,
                unlimited ? null : appliedTimeout,
                jobToken);
        }, jobToken, hostToken);
    }

    /// <summary>
    /// Runs work that turns a run's foreground command into a job, and then the job, as one of this worker's own: its token ends
    /// with the worker, which waits for it. False once the worker is stopping or before it has started.
    /// </summary>
    internal bool TryAdopt(Func<CancellationToken, Task> job)
    {
        lock (_adopted)
        {
            if (_jobsLifetime is not { } lifetime) return false;
            _adopted.Add(Task.Run(() => job(lifetime), CancellationToken.None));
            return true;
        }
    }

    /// <summary>
    /// A command already running in the foreground, whose job row and receipt are committed: records its end like any job's.
    /// Takes over the lease and the cancellation registration of <paramref name="claim"/>.
    /// </summary>
    internal Task FollowMovedAsync(JobClaim claim, Dispatch dispatch, Task<ExecTool.ExecResult> execution, CancellationToken jobToken,
        CancellationToken hostToken) =>
        SettleAsync(claim, dispatch, async _ =>
        {
            var result = await execution;
            return new(result.Status, result.ExitCode, result.Error ?? result.StdoutSpillError ?? result.StderrSpillError,
                result.StdoutByteCount, result.StderrByteCount, result.ProcessSettlementConfirmed, result.Fence, result.ExecutionId,
                // An exit code comes only after both streams ended.
                result is { ExitCode: not null, StdoutSpillError: null, StderrSpillError: null });
        }, jobToken, hostToken);

    // From the dispatch to the recorded end. Whatever happens on the way, the row gets one final state, and its slot is
    // released only with proof that the processes are gone.
    private async Task SettleAsync(JobClaim claim, Dispatch dispatch, Func<Dispatch, Task<ExecFileResult>> execute,
        CancellationToken jobToken, CancellationToken hostToken)
    {
        long stdoutBytes = 0;
        long stderrBytes = 0;
        var outputMeasured = false;
        var processSettled = false;
        string status;
        int? exitCode = null;
        string? error = null;
        try
        {
            var result = await execute(dispatch);
            status = result.Status;
            exitCode = result.ExitCode;
            error = result.Error;
            stdoutBytes = result.StdoutBytes;
            stderrBytes = result.StderrBytes;
            outputMeasured = result.OutputDrainConfirmed;
            if (result.Fence != dispatch.Fence || result.ExecutionId != claim.Id)
                throw new InvalidOperationException("Background result does not match its execution fence; settlement remains unconfirmed.");
            processSettled = result.ProcessSettlementConfirmed;
        }
        catch (ExecJobDispatchRevokedException)
        {
            status = "cancelled";
            error = "Background command no longer had authority to start.";
        }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested)
        {
            status = "interrupted"; error = "Server stopped while this background command was executing.";
        }
        catch (OperationCanceledException) when (jobToken.IsCancellationRequested)
        {
            status = "cancelled"; error = "Background command was cancelled.";
        }
        catch (Exception exception) when (dispatch.Fence is not null && exception is HttpRequestException or IOException
            or OperationCanceledException or ObjectDisposedException or ForegroundSettlementException)
        {
            // The connection broke, or this server dropped it because the environment is ending.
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

        if (dispatch.Fence is not { } dispatched) processSettled = true; // No native request could create a child.
        else if (!processSettled)
        {
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                var proof = await dispatch.Lease!.Runtime.CancelFileExecutionAsync(dispatched, claim.Id, cleanupDeadline.Token);
                processSettled = proof.SettlementConfirmed && proof.Fence == dispatched && proof.ExecutionId == claim.Id;
                if (!processSettled) error = Bound((error ?? "Background command ended.") + " Process settlement is unconfirmed; lease remains held. " + proof.Error, 1000);
                else if (proof.Error is not null) error = Bound((error ?? "Background command ended.") + " Cleanup warning: " + proof.Error, 1000);
            }
            catch (Exception cleanupFailure)
            {
                error = Bound((error ?? "Background command ended.") + " Process cleanup could not be confirmed; lease remains held. " + cleanupFailure.Message, 1000);
            }
        }

        var moved = claim.Moved ? new MovedCommandNotice() : null;
        if ((!outputMeasured || claim.Moved) && dispatch.Workspace is { } workspace)
        {
            var stdout = ExecJobStore.ReadTail(workspace, claim.ConversationId, claim.Id, claim.StdoutPath, "stdout.log");
            var stderr = ExecJobStore.ReadTail(workspace, claim.ConversationId, claim.Id, claim.StderrPath, "stderr.log");
            if (!outputMeasured) (stdoutBytes, stderrBytes) = (stdout.Bytes, stderr.Bytes);
            if (claim.Moved) moved = new(stdout, stderr, claim.MakesFile);
        }

        try
        {
            await CompleteAsync(claim, status, exitCode, error, claim.StdoutPath, claim.StderrPath,
                stdoutBytes,
                stderrBytes,
                outputMeasured,
                processSettled,
                moved,
                CancellationToken.None);
        }
        finally
        {
            cancellationCoordinator.Complete(claim.Id);
            if (dispatch.Lease is { } lease) await lease.DisposeAsync();
        }
    }

    private async Task<bool> VoiceAuthorityCurrentAsync(Guid owner, Guid origin, CancellationToken token)
    {
        await using var db = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand($"""
            SELECT {EsphomeVoiceLineage.RunCurrentSql("origin")}
            FROM runs origin WHERE origin.id=@origin AND origin.owner_user_id=@owner AND origin.status<>'cancelled'
            """, db.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("origin", origin);
        return await command.ExecuteScalarAsync(token) is true;
    }

    private async Task<bool> PersistOutputPathsAsync(
        JobClaim claim,
        string stdoutRelativePath,
        string stderrRelativePath,
        ExecFileFence fence,
        Guid lifecycleGeneration,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerId, token);
        var connection = ownerDb.Connection;
        // A revoked voice generation still gets claimed and settled so it cannot occupy the queue indefinitely.
        await using var command = new NpgsqlCommand($"""
            UPDATE exec_jobs job
            SET stdout_path=@stdout_path, stderr_path=@stderr_path,
                execution_runtime_instance_id=@instance,execution_runtime_generation=@generation,
                execution_lifecycle_generation=@lifecycle
            WHERE job.id=@id AND job.owner_user_id=@owner AND job.conversation_id=@conversation
              AND job.status='running' AND (@voice_origin IS NULL OR EXISTS (
                  SELECT 1 FROM runs origin
                  WHERE origin.id=@voice_origin AND origin.owner_user_id=job.owner_user_id
                    AND origin.status<>'cancelled'
                    AND {EsphomeVoiceLineage.RunCurrentSql("origin")}));
            """, connection);
        command.Parameters.AddWithValue("id", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("stdout_path", stdoutRelativePath);
        command.Parameters.AddWithValue("stderr_path", stderrRelativePath);
        command.Parameters.AddWithValue("instance", fence.RuntimeInstanceId);
        command.Parameters.AddWithValue("generation", fence.Generation);
        command.Parameters.AddWithValue("lifecycle", lifecycleGeneration);
        command.Parameters.Add("voice_origin", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
            (object?)claim.VoiceOriginRunId ?? DBNull.Value;
        if (await command.ExecuteNonQueryAsync(token) != 1)
            return false;
        await ownerDb.CommitAsync(token);
        deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerId, claim.ConversationId);
        return true;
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
        bool processSettled, MovedCommandNotice? moved, CancellationToken token)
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
                completed.StdoutBytes, completed.StderrBytes, token, moved);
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
        string TimeoutPolicy, int TimeoutSeconds, Guid? VoiceOriginRunId = null, bool Moved = false, bool MakesFile = false)
    {
        internal string StdoutPath => ExecJobStore.JobOutputPath(ConversationId, Id, "stdout.log");
        internal string StderrPath => ExecJobStore.JobOutputPath(ConversationId, Id, "stderr.log");
    }

    /// <summary>Where a job runs, filled in as it gets there. With a fence, its command may have reached the runtime.</summary>
    internal sealed class Dispatch
    {
        internal string? Workspace { get; set; }
        internal OwnerRuntimeLease? Lease { get; set; }
        internal ExecFileFence? Fence { get; set; }
    }

    private sealed class ExecJobDispatchRevokedException : Exception;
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
