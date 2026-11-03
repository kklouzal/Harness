using System.Collections.Concurrent;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Background device jobs (specification 4.2 and 17.4). A device job is an ordinary <c>exec_jobs</c> row
/// carrying <c>device_id</c> and <c>device_job_id</c>, so <c>exec_status</c>, <c>exec_history</c>, wakes and
/// <c>steer_on_complete</c> read it as usual, with its output in the usual log files on Harness. It has no
/// sidecar slot or Landlock domain: its row is settled from the start, which keeps it out of the sidecar's
/// capacity accounting, and only the device's own 4-job limit applies.
/// </summary>
internal sealed class DeviceJobSupervisor(
    IConfiguration configuration,
    ExecutionRootResolver executionRoots,
    ExecJobWakeSignal wakeSignal,
    ExecJobCancellationCoordinator cancellationCoordinator,
    DatabaseInitializationReadiness readiness,
    AssistantDeltaBroadcaster deltaBroadcaster,
    ICompanionDeviceRouter router,
    TimeProvider time,
    ILogger<DeviceJobSupervisor> logger,
    ConversationWakeStore? conversationWakeStore = null,
    ConversationWakeSignal? conversationWakeSignal = null,
    NodeToolOptions? options = null) : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(2);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    private readonly NodeToolOptions _options = options ?? new();
    private readonly ConcurrentDictionary<Guid, Task> _following = new();
    private readonly SemaphoreSlim _attached = new(0);

    private sealed record DeviceJob(Guid Id, Guid OwnerId, Guid AgentId, Guid ConversationId, string Command, Guid DeviceId, string? DeviceJobId, Guid ToolExecutionId, int TimeoutSeconds);

    /// <summary>The durable row, committed before anything reaches the device, so a job can never run unrecorded.</summary>
    internal async Task<Guid> ReserveAsync(RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId, string command, Guid deviceId,
        string timeoutPolicy, int timeoutSeconds, bool steerOnComplete, CancellationToken token)
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id, command,
                timeout_policy, timeout_seconds, steer_on_complete, status, started_at, process_settled_at, device_id, stdout_path, stderr_path)
            VALUES (@id, @owner, @agent, @conversation, @run, @tool, @command, @policy, @timeout, @steer, 'running',
                clock_timestamp(), clock_timestamp(), @device, @stdout, @stderr);
            """, connection);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("owner", claim.OwnerUserId);
        insert.Parameters.AddWithValue("agent", agentId);
        insert.Parameters.AddWithValue("conversation", claim.ConversationId);
        insert.Parameters.AddWithValue("run", claim.Id);
        insert.Parameters.AddWithValue("tool", toolExecutionId);
        insert.Parameters.AddWithValue("command", command);
        insert.Parameters.AddWithValue("policy", timeoutPolicy);
        insert.Parameters.AddWithValue("timeout", timeoutSeconds);
        insert.Parameters.AddWithValue("steer", steerOnComplete);
        insert.Parameters.AddWithValue("device", deviceId);
        insert.Parameters.AddWithValue("stdout", ExecJobStore.JobOutputPath(claim.ConversationId, id, "stdout.log"));
        insert.Parameters.AddWithValue("stderr", ExecJobStore.JobOutputPath(claim.ConversationId, id, "stderr.log"));
        await insert.ExecuteNonQueryAsync(token);
        return id;
    }

    internal async Task AttachAsync(Guid ownerId, Guid jobId, string deviceJobId, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var update = new NpgsqlCommand(
            "UPDATE exec_jobs SET device_job_id=@device_job WHERE id=@id AND owner_user_id=@owner AND device_id IS NOT NULL;", connection);
        update.Parameters.AddWithValue("device_job", deviceJobId);
        update.Parameters.AddWithValue("id", jobId);
        update.Parameters.AddWithValue("owner", ownerId);
        await update.ExecuteNonQueryAsync(token);
        _attached.Release();
    }

    /// <summary>
    /// A start that did not produce a job. Refused before any effect, the row is removed, because no job
    /// ever existed. With an unknown outcome it stays, reported interrupted, and nothing is repeated.
    /// </summary>
    internal async Task AbandonAsync(RunWorker.RunClaim claim, Guid jobId, CompanionCallOutcome outcome, string error, CancellationToken token)
    {
        if (outcome.Error?.MayHaveExecuted != true && outcome.Status != "unknown")
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(token);
            await using var delete = new NpgsqlCommand("DELETE FROM exec_jobs WHERE id=@id AND owner_user_id=@owner AND device_job_id IS NULL;", connection);
            delete.Parameters.AddWithValue("id", jobId);
            delete.Parameters.AddWithValue("owner", claim.OwnerUserId);
            await delete.ExecuteNonQueryAsync(token);
            return;
        }
        await CompleteAsync(jobId, claim.OwnerUserId, claim.ConversationId, "", "interrupted", null, TextBounds.BoundDiagnostic(error, 1000), 0, 0, token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            await SettleCrashWindowAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    foreach (var job in await ReadRunningAsync(stoppingToken))
                        if (_following.TryAdd(job.Id, Task.CompletedTask))
                            _following[job.Id] = FollowObservedAsync(job, stoppingToken);
                }
                catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException)
                {
                    // A database outage ends no job, and an unhandled failure here would stop the host.
                    logger.LogWarning(exception, "Could not read running device jobs; trying again");
                }
                foreach (var (id, task) in _following)
                    if (task.IsCompleted) _following.TryRemove(id, out _);
                await _attached.WaitAsync(ScanInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            // Rows stay running: the next start follows them again. The device owns the processes.
            await Task.WhenAll(_following.Values.Select(task => task.ContinueWith(static _ => { }, TaskScheduler.Default)));
        }
    }

    // What a previous server lifetime left: no call in flight has a sender now, and a row whose start
    // never got its handle cannot be followed. Both become unknown, and neither is ever repeated. The
    // connection that carried them is gone too, and a device cancels owned jobs when that happens (12.3).
    internal async Task SettleCrashWindowAsync(CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using (var calls = new NpgsqlCommand(
            "UPDATE companion_device_calls SET state='unknown', completed_at=clock_timestamp() WHERE state='started';", connection))
            await calls.ExecuteNonQueryAsync(token);
        var orphans = new List<(Guid Id, Guid Owner, Guid Conversation)>();
        await using (var read = new NpgsqlCommand(
            "SELECT id, owner_user_id, conversation_id FROM exec_jobs WHERE device_id IS NOT NULL AND status='running' AND device_job_id IS NULL;", connection))
        await using (var reader = await read.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) orphans.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
        foreach (var (id, owner, conversation) in orphans)
            await CompleteAsync(id, owner, conversation, "", "interrupted", null,
                "The server restarted while this command was being started; it may or may not have run. Inspect the device before repeating it. No command was replayed.", 0, 0, token);
    }

    private async Task<IReadOnlyList<DeviceJob>> ReadRunningAsync(CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT id, owner_user_id, agent_id, conversation_id, command, device_id, device_job_id, tool_execution_id, timeout_seconds
            FROM exec_jobs WHERE device_id IS NOT NULL AND status='running' AND device_job_id IS NOT NULL;
            """, connection);
        var jobs = new List<DeviceJob>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            jobs.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4), reader.GetGuid(5),
                reader.GetString(6), reader.GetGuid(7), reader.GetInt32(8)));
        return jobs;
    }

    private async Task FollowObservedAsync(DeviceJob job, CancellationToken hostToken)
    {
        try { await FollowAsync(job, hostToken); }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Error))
                logger.LogError(exception, "Following device job {JobId} failed", job.Id);
            // Reported, not left running forever; the device keeps its own limits on the process.
            await CompleteAsync(job.Id, job.OwnerId, job.ConversationId, job.Command, "execution_failed", null,
                "Harness could not follow this command on the device; its outcome is unknown. Inspect the device before repeating it. No command was replayed.", 0, 0, CancellationToken.None);
        }
    }

    private async Task FollowAsync(DeviceJob job, CancellationToken hostToken)
    {
        using var jobCancellation = cancellationCoordinator.Register(job.Id, hostToken);
        try { await FollowRegisteredAsync(job, jobCancellation.Token, hostToken); }
        finally { cancellationCoordinator.Complete(job.Id); }
    }

    private async Task FollowRegisteredAsync(DeviceJob job, CancellationToken token, CancellationToken hostToken)
    {
        var workspace = (await executionRoots.ResolveAsync(job.AgentId, job.ConversationId, hostToken)).ServerPath;
        ExecJobStore.EnsureJobDirectory(workspace, job.ConversationId, job.Id);
        var stdoutRelative = ExecJobStore.JobOutputPath(job.ConversationId, job.Id, "stdout.log");
        var stderrRelative = ExecJobStore.JobOutputPath(job.ConversationId, job.Id, "stderr.log");
        await using var stdout = OpenLog(workspace, stdoutRelative);
        await using var stderr = OpenLog(workspace, stderrRelative);
        // Resuming after a server restart reads on from what the logs already hold.
        var poll = new DeviceJobPoll(router, job.DeviceId, job.DeviceJobId!, _options.PollInterval, time, stdout.Length, stderr.Length);
        DeviceJobTerminal terminal;
        var cancelled = false;
        try
        {
            terminal = await poll.RunAsync(async (chunk, isError, cancellation) =>
            {
                await (isError ? stderr : stdout).WriteAsync(chunk, cancellation);
                await (isError ? stderr : stdout).FlushAsync(cancellation);
            }, TimeSpan.FromSeconds(job.TimeoutSeconds + 30), _options.BackgroundReconnectGrace, token);
        }
        catch (OperationCanceledException) when (!hostToken.IsCancellationRequested)
        {
            // exec_cancel already recorded the terminal state; this asks the device to stop and collects what is left.
            cancelled = true;
            terminal = await StopAsync(job, poll, stdout, stderr, hostToken);
        }
        var (status, exitCode, error) = terminal.Describe();
        if (cancelled) (status, exitCode, error) = ("cancelled", null, "Background command was cancelled.");
        else if (terminal.Outcome == DeviceJobEnd.TimedOut) await SendCancelAsync(job, hostToken);
        await stdout.FlushAsync(hostToken);
        await stderr.FlushAsync(hostToken);
        await CompleteAsync(job.Id, job.OwnerId, job.ConversationId, job.Command, status, exitCode, error, stdout.Length, stderr.Length, CancellationToken.None);
    }

    private async Task<DeviceJobTerminal> StopAsync(DeviceJob job, DeviceJobPoll poll, FileStream stdout, FileStream stderr, CancellationToken hostToken)
    {
        await SendCancelAsync(job, hostToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(CompanionProtocol.ShutdownDeadlineSeconds * 2));
        try
        {
            return await poll.RunAsync(async (chunk, isError, cancellation) =>
                await (isError ? stderr : stdout).WriteAsync(chunk, cancellation),
                TimeSpan.FromSeconds(CompanionProtocol.ShutdownDeadlineSeconds), TimeSpan.FromSeconds(2), deadline.Token);
        }
        catch (OperationCanceledException) when (!hostToken.IsCancellationRequested)
        {
            return new(DeviceJobEnd.Lost, null, false);
        }
    }

    private async Task SendCancelAsync(DeviceJob job, CancellationToken hostToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(CompanionProtocol.ShutdownDeadlineSeconds));
        try
        {
            await router.CallAsync(job.DeviceId, new CompanionCall(CompanionProtocol.Methods.ProcessCancel, new CompanionJobParams(job.DeviceJobId!)), deadline.Token);
        }
        catch (OperationCanceledException) when (!hostToken.IsCancellationRequested)
        {
            // A lost connection cancels owned jobs on the device (12.3).
        }
    }

    private static FileStream OpenLog(string workspace, string relative)
    {
        using var parent = WorkspaceFileSystem.OpenParent(workspace, relative, createParents: true);
        return parent.OpenOrAppendFile(parent.FileName);
    }

    // The same terminal transition and wake as a sidecar job, so a cancelled job stays cancelled.
    private async Task CompleteAsync(Guid jobId, Guid ownerId, Guid conversationId, string commandText, string status, int? exitCode, string? error,
        long stdoutBytes, long stderrBytes, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status=CASE WHEN status='cancelled' THEN status ELSE @status END,
                completed_at=GREATEST(completed_at, clock_timestamp(), started_at),
                exit_code=CASE WHEN status='cancelled' THEN NULL ELSE @exit END,
                error=CASE WHEN status='cancelled' THEN error ELSE @error END,
                stdout_bytes=@stdout_bytes, stderr_bytes=@stderr_bytes, output_drained=true
            WHERE id=@id AND owner_user_id=@owner AND device_id IS NOT NULL AND status IN ('running','cancelled')
            RETURNING status, completed_at, exit_code, error, command;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("exit", NpgsqlDbType.Integer, (object?)exitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("error", NpgsqlDbType.Text, (object?)(error is null ? null : TextBounds.BoundDiagnostic(error, 1000)) ?? DBNull.Value);
        command.Parameters.AddWithValue("stdout_bytes", stdoutBytes);
        command.Parameters.AddWithValue("stderr_bytes", stderrBytes);
        string? finalStatus = null;
        DateTime completedAt = default;
        int? finalExit = null;
        string? finalError = null;
        string finalCommand = commandText;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token))
            {
                finalStatus = reader.GetString(0);
                completedAt = reader.GetDateTime(1);
                finalExit = reader.IsDBNull(2) ? null : reader.GetInt32(2);
                finalError = reader.IsDBNull(3) ? null : reader.GetString(3);
                finalCommand = reader.GetString(4);
            }
        }
        // ExecJobStore.CancelAsync already enqueued the wake for a cancelled job, and the unique key keeps a repeat harmless.
        if (finalStatus is not null && conversationWakeStore is not null)
            await conversationWakeStore.EnqueueExecCompletionAsync(connection, transaction, jobId, ownerId, conversationId, finalCommand, finalStatus,
                completedAt, finalExit, finalError, stdoutBytes, stderrBytes, token);
        await transaction.CommitAsync(token);
        wakeSignal.SignalCompleted(jobId);
        conversationWakeSignal?.Signal();
        deltaBroadcaster.NotifyDurableStateChanged(ownerId, conversationId);
    }
}
