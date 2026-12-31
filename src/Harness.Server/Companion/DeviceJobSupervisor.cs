using System.Collections.Concurrent;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Background device jobs (specification 4.2 and 17.4). A device job is an ordinary <c>exec_jobs</c> row
/// carrying <c>device_id</c> and <c>device_job_id</c>, so <c>exec_status</c>, <c>exec_history</c>, wakes and
/// <c>steer_on_complete</c> read it as usual, with its output in the usual log files on Harness. It has no
/// execution-container slot or Landlock domain: its row is settled from the start, which keeps it out of the execution container's
/// capacity accounting, and only the device's own 4-job limit applies. An interactive device session is
/// the same row with its terminal size: it lists with its run's sessions, ends with its run as a Harness
/// session does, wakes nobody unless its device was lost, and stops at the same retained-output limit.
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
    NodeToolOptions? options = null,
    IHostApplicationLifetime? lifetime = null,
    DeviceJobWakeSignal? wake = null) : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TerminalBytesInterval = TimeSpan.FromSeconds(2);
    internal const string OutputLimitStatus = "execution_failed";
    internal const string OutputLimitMessage = "This session reached its 1 MiB output limit and was ended on the device.";
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    private readonly NodeToolOptions _options = options ?? new();
    private readonly ConcurrentDictionary<Guid, Task> _following = new();
    private readonly ConcurrentDictionary<Guid, byte> _endedWithRun = new();
    private readonly ConcurrentDictionary<Guid, byte> _fenced = new();
    private readonly DeviceJobWakeSignal _wake = wake ?? new();

    private sealed record DeviceJob(Guid Id, Guid OwnerId, Guid AgentId, Guid ConversationId, string Command, Guid DeviceId, string? DeviceJobId, Guid ToolExecutionId, int TimeoutSeconds,
        bool Interactive, bool RunActive);

    /// <summary>The durable row, committed before anything reaches the device, so a job can never run unrecorded.</summary>
    internal async Task<Guid> ReserveAsync(RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId, string command, Guid deviceId,
        string timeoutPolicy, int timeoutSeconds, bool steerOnComplete, bool yields, (int Rows, int Columns)? terminal, CancellationToken token)
    {
        var id = yields ? toolExecutionId : Guid.NewGuid(); // As ExecJobStore.EnqueueAsync.
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, token);
        var connection = scope.Connection;
        await using var insert = new NpgsqlCommand("""
            INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id, command,
                timeout_policy, timeout_seconds, steer_on_complete, status, started_at, process_settled_at, device_id, stdout_path, stderr_path, pty_rows, pty_columns)
            VALUES (@id, @owner, @agent, @conversation, @run, @tool, @command, @policy, @timeout, @steer, 'running',
                clock_timestamp(), clock_timestamp(), @device, @stdout, @stderr, @rows, @columns);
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
        insert.Parameters.Add("rows", NpgsqlDbType.Integer).Value = (object?)terminal?.Rows ?? DBNull.Value;
        insert.Parameters.Add("columns", NpgsqlDbType.Integer).Value = (object?)terminal?.Columns ?? DBNull.Value;
        await insert.ExecuteNonQueryAsync(token);
        return id;
    }

    /// <param name="yields">The turn ends to wait for the job. Not before it has started: a start without an answer leaves the turn to go on.</param>
    internal async Task AttachAsync(Guid ownerId, Guid jobId, string deviceJobId, bool yields, CancellationToken token)
    {
        await using (var scope = await OwnerDb.ScopeAsync(_connectionString, ownerId, token))
        await using (var update = new NpgsqlCommand(
            "UPDATE exec_jobs SET device_job_id=@device_job, moved=@yields, yielded=@yields WHERE id=@id AND owner_user_id=@owner AND device_id IS NOT NULL;", scope.Connection, scope.Transaction))
        {
            update.Parameters.AddWithValue("device_job", deviceJobId);
            update.Parameters.AddWithValue("yields", yields);
            update.Parameters.AddWithValue("id", jobId);
            update.Parameters.AddWithValue("owner", ownerId);
            await update.ExecuteNonQueryAsync(token);
        }
        _wake.Signal();
    }

    /// <summary>
    /// The server is stopping, so nothing here is closing a session for its own reasons: the run has been stopped, not finished.
    /// A session is left to the dropped connection (12.3), and the next start reports it interrupted, with a wake.
    /// </summary>
    internal bool HostStopping => lifetime?.ApplicationStopping.IsCancellationRequested == true;

    internal async Task ResizeTerminalAsync(Guid ownerId, Guid sessionId, int rows, int columns, CancellationToken token)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, ownerId, token);
        var connection = scope.Connection;
        await using var update = new NpgsqlCommand(
            "UPDATE exec_jobs SET pty_rows=@rows, pty_columns=@columns WHERE id=@id AND owner_user_id=@owner AND pty_rows IS NOT NULL;", connection);
        update.Parameters.AddWithValue("rows", rows);
        update.Parameters.AddWithValue("columns", columns);
        update.Parameters.AddWithValue("id", sessionId);
        update.Parameters.AddWithValue("owner", ownerId);
        await update.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// A start that did not produce a job. Refused before any effect, the row is removed, because no job
    /// ever existed. With an unknown outcome it stays, reported interrupted, and nothing is repeated.
    /// </summary>
    internal async Task AbandonAsync(RunWorker.RunClaim claim, Guid jobId, CompanionCallOutcome outcome, string error, CancellationToken token)
    {
        if (outcome.Error?.MayHaveExecuted != true && outcome.Status != "unknown")
        {
            await using var scope = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, token);
            var connection = scope.Connection;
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
                var again = false;
                try
                {
                    await ScanAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException)
                {
                    // A database outage ends no job, and an unhandled failure here would stop the host.
                    logger.LogWarning(exception, "Could not read running device jobs; trying again");
                    again = true;
                }
                foreach (var (id, task) in _following)
                    if (task.IsCompleted && _following.TryRemove(id, out _))
                    {
                        _fenced.TryRemove(id, out _);
                        _endedWithRun.TryRemove(id, out _);
                        again = true;
                    }
                // While a job is followed, each pass also looks at its run and account. With none, a started job or a changed
                // account signals. A pass that failed is repeated, and so is one that dropped a follower: a database outage can
                // have ended it while its job still runs.
                await _wake.WaitAsync(again || !_following.IsEmpty ? ScanInterval : _wake.Idle(ScanInterval), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            // Rows stay running: the next start follows them, and reads how each ended. The connection this process
            // held is gone, so the device has cancelled what it owned (12.3), and only an unreachable one goes unread.
            await Task.WhenAll(_following.Values.Select(task => task.ContinueWith(static _ => { }, TaskScheduler.Default)));
        }
    }

    // One pass over every account, because a job outlives its account's state: it is followed until it settles.
    // The account's durable state also decides its device fence here, within this pass's interval, so a change
    // this process was never told about, or that came before it started, still takes effect (spec 15.4).
    // Only accounts with a running device job are read in their own transaction (harness_owners_with_device_jobs).
    internal async Task ScanAsync(CancellationToken token)
    {
        foreach (var (owner, active, running) in await ReadAccountsAsync(token))
        {
            if (active) router.UnfenceOwner(owner);
            else router.FenceOwner(owner, closeSessions: true);
            if (!running) continue;
            foreach (var job in await ReadRunningAsync(owner, token))
            {
                if (_following.TryAdd(job.Id, Task.CompletedTask))
                    _following[job.Id] = FollowObservedAsync(job, token);
                if (HostStopping || !_following.TryGetValue(job.Id, out var following) || following.IsCompleted) continue;
                // What keeps a session from outliving what could reach it: the run closes its own
                // sessions, within a bounded time, and a run that could not, or a previous server
                // lifetime's, leaves them here. An unreachable device cancels its own on disconnect.
                if (job is { Interactive: true, RunActive: false } && _endedWithRun.TryAdd(job.Id, 0))
                    cancellationCoordinator.Cancel(job.Id);
                // A disabled account's admitted work ends here, and is never started again.
                else if (!active && _fenced.TryAdd(job.Id, 0))
                    cancellationCoordinator.Cancel(job.Id);
            }
        }
    }

    private async Task<IReadOnlyList<(Guid Owner, bool Active, bool Running)>> ReadAccountsAsync(CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, token);
        await using var command = new NpgsqlCommand($"""
            SELECT account.id, account.state = '{AccountStates.Active}', running.id IS NOT NULL
            FROM users account LEFT JOIN harness_owners_with_device_jobs() AS running(id) ON running.id = account.id
            ORDER BY account.id
            """, connection);
        var accounts = new List<(Guid, bool, bool)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) accounts.Add((reader.GetGuid(0), reader.GetBoolean(1), reader.GetBoolean(2)));
        return accounts;
    }

    // What a previous server lifetime left: no call in flight has a sender now, and a row whose start
    // never got its handle cannot be followed. Both become unknown, and neither is ever repeated. The
    // connection that carried them is gone too, and a device cancels owned jobs when that happens (12.3).
    internal async Task SettleCrashWindowAsync(CancellationToken token)
    {
        foreach (var owner in await AccountDirectory.AllOwnersAsync(_connectionString, token))
        {
            var orphans = new List<(Guid Id, Guid Conversation, bool Moved)>();
            await using (var scope = await OwnerDb.ScopeAsync(_connectionString, owner, token))
            {
                await using (var calls = new NpgsqlCommand(
                    "UPDATE companion_device_calls SET state='unknown', completed_at=clock_timestamp() WHERE owner_user_id=@owner AND state='started';",
                    scope.Connection, scope.Transaction))
                {
                    calls.Parameters.AddWithValue("owner", owner);
                    await calls.ExecuteNonQueryAsync(token);
                }
                await using var read = new NpgsqlCommand(
                    "SELECT id, conversation_id, moved FROM exec_jobs WHERE owner_user_id=@owner AND device_id IS NOT NULL AND status='running' AND device_job_id IS NULL;",
                    scope.Connection, scope.Transaction);
                read.Parameters.AddWithValue("owner", owner);
                await using var reader = await read.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) orphans.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetBoolean(2)));
            }
            foreach (var (id, conversation, moved) in orphans)
                await CompleteAsync(id, owner, conversation, "", "interrupted", null, moved
                    // Followed by the server alone after it moved to the background (ForegroundCommands), so it never has a handle here.
                    ? "The server restarted while this command was running on the device, which ends it there. How far it got is unknown. No command was replayed."
                    : "The server restarted while this command was being started; it may or may not have run. Inspect the device before repeating it. No command was replayed.", 0, 0, token);
        }
    }

    private async Task<IReadOnlyList<DeviceJob>> ReadRunningAsync(Guid owner, CancellationToken token)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT job.id, job.owner_user_id, job.agent_id, job.conversation_id, job.command, job.device_id, job.device_job_id, job.tool_execution_id, job.timeout_seconds,
                   job.pty_rows IS NOT NULL, EXISTS (SELECT 1 FROM runs run WHERE run.id=job.originating_run_id AND run.status='running')
            FROM exec_jobs job WHERE job.owner_user_id=@owner AND job.device_id IS NOT NULL AND job.status='running' AND job.device_job_id IS NOT NULL;
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        var jobs = new List<DeviceJob>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            jobs.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4), reader.GetGuid(5),
                reader.GetString(6), reader.GetGuid(7), reader.GetInt32(8), reader.GetBoolean(9), reader.GetBoolean(10)));
        return jobs;
    }

    private async Task FollowObservedAsync(DeviceJob job, CancellationToken hostToken)
    {
        try { await FollowAsync(job, hostToken); }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested) { }
        catch (Exception exception) when (DatabaseFailure.IsTransient(exception))
        {
            // Nothing is known to be wrong with the job: the next pass follows it from where its logs end.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Could not start following device job {JobId}; trying again", job.Id);
        }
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
        var workspace = (await executionRoots.ResolveAsync(job.OwnerId, job.AgentId, job.ConversationId, hostToken)).ServerPath;
        ExecJobStore.EnsureJobDirectory(workspace, job.ConversationId, job.Id);
        var stdoutRelative = ExecJobStore.JobOutputPath(job.ConversationId, job.Id, "stdout.log");
        var stderrRelative = ExecJobStore.JobOutputPath(job.ConversationId, job.Id, "stderr.log");
        await using var stdout = OpenLog(workspace, stdoutRelative);
        await using var stderr = OpenLog(workspace, stderrRelative);
        // Resuming after a server restart reads on from what the logs already hold.
        var poll = new DeviceJobPoll(router, job.DeviceId, job.DeviceJobId!, _options.PollInterval, time, stdout.Length, stderr.Length);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        var limitReached = false;
        var reported = time.GetUtcNow();
        ValueTask WriteAsync(ReadOnlyMemory<byte> chunk, bool isError, CancellationToken cancellation)
        {
            // As a Harness session: the first 1 MiB, then it ends, so the browser's and the model's cursors lose nothing.
            if (job.Interactive && !isError && stdout.Length + chunk.Length > ExecInteractiveTool.MaxSessionOutputBytes)
            {
                chunk = chunk[..(int)Math.Max(0, ExecInteractiveTool.MaxSessionOutputBytes - stdout.Length)];
                limitReached = true;
                limit.Cancel();
            }
            return WriteChunkAsync(isError ? stderr : stdout, chunk, cancellation);
        }
        DeviceJobTerminal terminal;
        var cancelled = false;
        var endedWithRun = false;
        try
        {
            terminal = await poll.RunAsync(async (chunk, isError, cancellation) =>
            {
                await WriteAsync(chunk, isError, cancellation);
                if (job.Interactive && time.GetUtcNow() - reported >= TerminalBytesInterval)
                {
                    reported = time.GetUtcNow();
                    await ReportTerminalBytesAsync(job, stdout.Length, CancellationToken.None);
                }
            }, TimeSpan.FromSeconds(job.TimeoutSeconds + 30), _options.BackgroundReconnectGrace, limit.Token);
        }
        catch (OperationCanceledException) when (!hostToken.IsCancellationRequested)
        {
            // exec_cancel already recorded the terminal state, or the run ended, or the session reached its limit.
            // This asks the device to stop and collects what is left.
            endedWithRun = _endedWithRun.ContainsKey(job.Id);
            cancelled = !limitReached && !endedWithRun;
            terminal = await StopAsync(job, poll, WriteAsync, hostToken);
        }
        var (status, exitCode, error) = terminal.Describe();
        if (cancelled) (status, exitCode, error) = ("cancelled", null, "Background command was cancelled.");
        else if (limitReached) (status, exitCode, error) = (OutputLimitStatus, null, OutputLimitMessage);
        // By the device's own account, which outlasts a restart: only process.cancel gives this reason, and a session is sent that
        // only by its model, its run or this class. One the device had already ended on losing its connection reports a lost device.
        else if (job.Interactive && terminal.State is { State: "cancelled", Reason: CompanionProtocol.JobCancelRequestedReason })
            (status, exitCode, error) = ("cancelled", null, "This session was closed.");
        else if (terminal.Outcome == DeviceJobEnd.TimedOut) await SendCancelAsync(job, hostToken);
        await stdout.FlushAsync(hostToken);
        await stderr.FlushAsync(hostToken);
        while (true)
        {
            try
            {
                await CompleteAsync(job.Id, job.OwnerId, job.ConversationId, job.Command, status, exitCode, error, stdout.Length, stderr.Length, CancellationToken.None, workspace);
                return;
            }
            catch (Exception exception) when (DatabaseFailure.IsTransient(exception))
            {
                // How it ended is known here, and an outage must not turn that into a failure.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Could not record how device job {JobId} ended; trying again", job.Id);
            }
            await Task.Delay(ScanInterval, time, hostToken);
        }
    }

    private static async ValueTask WriteChunkAsync(FileStream log, ReadOnlyMemory<byte> chunk, CancellationToken cancellation)
    {
        await log.WriteAsync(chunk, cancellation);
        await log.FlushAsync(cancellation);
    }

    // For the browser's "of 1 MiB" while a session runs; the terminal transition has the final count.
    private async Task ReportTerminalBytesAsync(DeviceJob job, long bytes, CancellationToken token)
    {
        try
        {
            await using var scope = await OwnerDb.ScopeAsync(_connectionString, job.OwnerId, token);
            var connection = scope.Connection;
            await using var update = new NpgsqlCommand("UPDATE exec_jobs SET stdout_bytes=@bytes WHERE id=@id AND owner_user_id=@owner AND status='running';", connection);
            update.Parameters.AddWithValue("bytes", bytes);
            update.Parameters.AddWithValue("id", job.Id);
            update.Parameters.AddWithValue("owner", job.OwnerId);
            await update.ExecuteNonQueryAsync(token);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            // A display figure: a database outage must not end the session.
            logger.LogDebug(exception, "Could not report a device session's output size");
        }
    }

    private async Task<DeviceJobTerminal> StopAsync(DeviceJob job, DeviceJobPoll poll, Func<ReadOnlyMemory<byte>, bool, CancellationToken, ValueTask> write, CancellationToken hostToken)
    {
        await SendCancelAsync(job, hostToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(CompanionProtocol.ShutdownDeadlineSeconds * 2));
        try
        {
            return await poll.RunAsync(write,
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

    // The same terminal transition and wake as an execution-container job, so a cancelled job stays cancelled.
    private async Task CompleteAsync(Guid jobId, Guid ownerId, Guid conversationId, string commandText, string status, int? exitCode, string? error,
        long stdoutBytes, long stderrBytes, CancellationToken token, string? workspace = null)
    {
        await using var work = await OwnerDb.BeginAsync(_connectionString, ownerId, token);
        var (connection, transaction) = (work.Connection, work.Transaction);
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status=CASE WHEN status='cancelled' THEN status ELSE @status END,
                completed_at=GREATEST(completed_at, clock_timestamp(), started_at),
                exit_code=CASE WHEN status='cancelled' THEN NULL ELSE @exit END,
                error=CASE WHEN status='cancelled' THEN error ELSE @error END,
                stdout_bytes=@stdout_bytes, stderr_bytes=@stderr_bytes, output_drained=true
            WHERE id=@id AND owner_user_id=@owner AND device_id IS NOT NULL AND status IN ('running','cancelled')
            RETURNING status, completed_at, exit_code, error, command, pty_rows IS NOT NULL, moved;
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
        var interactive = false;
        MovedCommandNotice? moved = null;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token))
            {
                finalStatus = reader.GetString(0);
                completedAt = reader.GetDateTime(1);
                finalExit = reader.IsDBNull(2) ? null : reader.GetInt32(2);
                finalError = reader.IsDBNull(3) ? null : reader.GetString(3);
                finalCommand = reader.GetString(4);
                interactive = reader.GetBoolean(5);
                if (reader.GetBoolean(6))
                    moved = workspace is null ? new() : new(
                        ExecJobStore.ReadTail(workspace, conversationId, jobId, ExecJobStore.JobOutputPath(conversationId, jobId, "stdout.log"), "stdout.log"),
                        ExecJobStore.ReadTail(workspace, conversationId, jobId, ExecJobStore.JobOutputPath(conversationId, jobId, "stderr.log"), "stderr.log"));
            }
        }
        // ExecJobStore.CancelAsync already enqueued the wake for a cancelled job, and the unique key keeps a repeat harmless.
        // A session ends with its run or by the model's own action: only a lost device is news (17.4).
        if (finalStatus is not null && conversationWakeStore is not null && (!interactive || finalStatus == "interrupted"))
            await conversationWakeStore.EnqueueExecCompletionAsync(connection, transaction, jobId, ownerId, conversationId, finalCommand, finalStatus,
                completedAt, finalExit, finalError, stdoutBytes, stderrBytes, token, moved);
        await work.CommitAsync(token);
        wakeSignal.SignalCompleted(jobId);
        conversationWakeSignal?.Signal();
        deltaBroadcaster.NotifyDurableStateChanged(ownerId, conversationId);
    }
}
