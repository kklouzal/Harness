using Npgsql;

internal sealed class AccountLifecycleWakeSignal : CoalescingWakeSignal;

/// <summary>
/// Coordinates what an account's authority change means for its work (spec 16.3). <see cref="AccountStore"/> commits the
/// denial, revokes sessions and records what is owed in one transaction, and closes streams before the change is
/// acknowledged. From there this settles server, device, provider and channel work in that order, then drains the owner's
/// Pod, then reports. Nothing here is a condition of denial: the account stays denied whether or not a step finishes, the
/// durable row names what is blocking, and <see cref="AccountLifecycleWorker"/> resumes after any interruption.
/// </summary>
internal sealed class AccountLifecycle(
    IConfiguration configuration,
    ChannelRouteLifecycle channels,
    CompanionDeviceManagement devices,
    IOwnerRuntimes owners,
    RunCancellationCoordinator runCancellation,
    ExecJobCancellationCoordinator jobCancellation,
    ExecJobWakeSignal jobWake,
    CodingTerminalService terminals,
    McpConnectionManager mcp,
    ProjectDiagnosticsScheduler diagnostics,
    OwnerWorkFence workFence,
    AccountPurge purge,
    AssistantDeltaBroadcaster broadcaster,
    AccountLifecycleWakeSignal wake,
    ILogger<AccountLifecycle> logger)
{
    private const int BatchSize = 200;
    // How long the administrative request waits for a first pass. The worker owns everything after it.
    internal static readonly TimeSpan InlineBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(5);
    // One wait inside a pass: closing terminals and MCP sessions, and cancelled background work leaving. What does not finish
    // within it goes on by itself, the pass reports it, and the next pass looks again.
    internal static readonly TimeSpan StepBound = TimeSpan.FromSeconds(5);

    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    /// <summary>
    /// Demotion suspends the owner's channel work and nothing else: private Chat, Cron and own native providers stay permitted
    /// (spec 16.1), and the store already ended the old sessions and their sign-ins. Promotion replays nothing.
    /// <see cref="ChannelLifecycleWorker"/> resumes a suspension an interruption cut short.
    /// </summary>
    internal async Task AfterRoleChangedAsync(Guid accountId, string role)
    {
        using var deadline = new CancellationTokenSource(InlineBudget);
        try { await channels.AfterRoleChangedAsync(accountId, role, deadline.Token); }
        catch (Exception failure) when (IsRetryable(failure))
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Suspending account {AccountId}'s channels was interrupted; the channel lifecycle sweep resumes it.", accountId);
        }
    }

    /// <summary>
    /// Fences at once, then gives the first settlement pass a bounded time before the Administrator's response. The request's
    /// own token is deliberately not used: an Administrator may be disabling their own session, and settlement does not
    /// depend on that browser staying connected.
    /// </summary>
    internal async Task AfterDisabledAsync(Guid accountId)
    {
        FenceNow(accountId);
        wake.Signal();
        using var deadline = new CancellationTokenSource(InlineBudget);
        try
        {
            await ReconcileRecordsAsync(deadline.Token);
            if (await ClaimAsync(accountId, deadline.Token) is { } claim) await ProcessAsync(claim, deadline.Token);
        }
        catch (Exception failure) when (IsRetryable(failure))
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "The first settlement pass for account {AccountId} did not finish; the worker resumes it.", accountId);
        }
    }

    /// <summary>The purge runs in the worker; a deletion is never finished inside a request.</summary>
    internal void AfterDeletionRequested(Guid accountId)
    {
        CancelBackgroundWork(accountId);
        wake.Signal();
    }

    // New work only. Whatever was cancelled stays cancelled, channel routes stay closed until their owner reopens them, a device's
    // own Stop Agent state is the device's, and work the Pod's generation could not prove ended stays quarantined by the coordinator.
    internal void AfterReactivated(Guid accountId) => devices.AfterAccountReactivated(accountId);

    private void FenceNow(Guid accountId)
    {
        CancelBackgroundWork(accountId);
        devices.AfterAccountDisabled(accountId);
    }

    private void CancelBackgroundWork(Guid owner)
    {
        var failedSignals = workFence.Cancel(owner);
        if (failedSignals != 0)
            logger.LogError("Cancelling background work for account {AccountId} raised callback errors in {Count} work scopes. Settlement still waits for the work to leave.", owner, failedSignals);
    }

    /// <summary>One worker pass. Returns how many accounts it visited.</summary>
    internal async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        await ReconcileRecordsAsync(cancellationToken);
        await ReopenSettledAsync(cancellationToken);
        var visited = 0;
        while (await ClaimAsync(null, cancellationToken) is { } claim)
        {
            await ProcessAsync(claim, cancellationToken);
            visited++;
        }
        return visited;
    }

    // A state written by anything but AccountStore, or from before this row existed, still gets its settlement; a row left
    // for an account no longer disabled owes nothing.
    private async Task ReconcileRecordsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH cleared AS (
                DELETE FROM account_lifecycle_settlements s USING users u
                WHERE s.user_id=u.id AND s.kind='disable' AND u.state<>'disabled' AND u.state<>'deleting'
                RETURNING 1)
            INSERT INTO account_lifecycle_settlements (user_id, kind, phase)
            SELECT u.id, CASE u.state WHEN 'deleting' THEN 'delete' ELSE 'disable' END, 'settling' FROM users u
            WHERE u.state IN ('disabled', 'deleting')
            ON CONFLICT (user_id) DO UPDATE SET kind='delete', phase='settling', settled_at=NULL, retry_at=NULL, blocker=NULL,
                updated_at=clock_timestamp()
                WHERE account_lifecycle_settlements.kind='disable' AND EXCLUDED.kind='delete';
            """, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Work a late admission slipped past an earlier pass: a settled account with live work is not settled. One statement per
    // disabled account per pass, and only for accounts in this state.
    private async Task ReopenSettledAsync(CancellationToken cancellationToken)
    {
        var settled = new List<Guid>();
        await using (var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken))
        await using (var read = new NpgsqlCommand("SELECT user_id FROM account_lifecycle_settlements WHERE phase='settled'", connection))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) settled.Add(reader.GetGuid(0));
        foreach (var owner in settled)
        {
            if (await ReadUnsettledWorkAsync(owner, cancellationToken) is null) continue;
            await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
            await using var reopen = new NpgsqlCommand("""
                UPDATE account_lifecycle_settlements SET phase='settling', settled_at=NULL, retry_at=NULL, updated_at=clock_timestamp()
                WHERE user_id=@id AND phase='settled'
                """, connection);
            reopen.Parameters.AddWithValue("id", owner);
            await reopen.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    internal sealed record Claim(Guid Owner, string Kind, string Phase, int Attempts);

    // The lease is retry_at: a crash leaves the row claimable when it passes, and a failed attempt pushes it further out.
    private async Task<Claim?> ClaimAsync(Guid? only, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE account_lifecycle_settlements s
            SET retry_at=clock_timestamp()+@lease, attempts=s.attempts+1, updated_at=clock_timestamp()
            WHERE s.user_id=(
                SELECT user_id FROM account_lifecycle_settlements
                WHERE phase IN ('settling', 'purging', 'files') AND (retry_at IS NULL OR retry_at<=clock_timestamp())
                  AND (@only IS NULL OR user_id=@only)
                ORDER BY requested_at, user_id
                FOR UPDATE SKIP LOCKED LIMIT 1)
            RETURNING s.user_id, s.kind, s.phase, s.attempts;
            """, connection);
        command.Parameters.AddWithValue("lease", ClaimLease);
        command.Parameters.Add("only", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)only ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3))
            : null;
    }

    private async Task ProcessAsync(Claim claim, CancellationToken cancellationToken)
    {
        try
        {
            var phase = claim.Phase;
            if (phase == "settling")
            {
                var blocker = await SettleOnceAsync(claim.Owner, claim.Kind == "delete", cancellationToken);
                if (blocker is not null)
                {
                    await RecordBlockedAsync(claim, blocker);
                    return;
                }
                phase = await RecordSettledAsync(claim, cancellationToken);
            }
            if (phase == "settled") return;
            if (phase == "purging")
            {
                await purge.PurgeDatabaseAsync(claim.Owner, cancellationToken);
                phase = "files";
            }
            await purge.DeleteFilesAsync(claim.Owner, cancellationToken);
            await purge.CompleteAsync(claim.Owner, cancellationToken);
            if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation("Account {AccountId} is deleted.", claim.Owner);
        }
        catch (AccountPurgeBlockedException blocked)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(blocked.InnerException, "The purge of account {AccountId} is waiting: {Blocker}.", claim.Owner, blocked.Code);
            await RecordBlockedAsync(claim, blocked.Code);
        }
        // Whatever failed, the account stays denied and its row names a bounded blocker, retried with backoff. Nothing may escape:
        // the worker would stop, and BackgroundService's default stops the host, while the row comes back after its lease.
        catch (Exception failure)
        {
            if (IsRetryable(failure))
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(failure, "Settling account {AccountId} failed; it will be retried.", claim.Owner);
            }
            else if (logger.IsEnabled(LogLevel.Error))
                logger.LogError(failure, "Settling account {AccountId} failed unexpectedly, which is a defect; it will be retried.", claim.Owner);
            await RecordBlockedAsync(claim, BlockerOf(failure));
        }
    }

    /// <summary>
    /// One idempotent pass over everything the account still has running. Returns null when all of it has settled, or the
    /// bounded code of what has not. A device or process that cannot confirm stays reported rather than assumed.
    /// </summary>
    internal async Task<string?> SettleOnceAsync(Guid owner, bool deleting, CancellationToken cancellationToken)
    {
        // Reactivated since this was claimed: its row is gone, and nothing below applies to an account with authority.
        if (!await AccountDeniedAsync(owner, cancellationToken)) return null;
        // Server: runs and their subagents (a child run is a run), background jobs, terminals.
        while (await CancelRunsAsync(owner, cancellationToken) > 0) { }
        while (await CancelJobsAsync(owner, cancellationToken) > 0) { }
        var terminalsClosed = await WithinStepAsync(terminals.CloseOwnerAsync(owner), cancellationToken);
        diagnostics.ForgetOwner(owner);
        // Device: the fence holds new work back and closes work sessions; DeviceJobSupervisor ends the owner's jobs from their rows.
        if (deleting) await devices.AfterAccountDeletingAsync(owner, cancellationToken);
        else devices.AfterAccountDisabled(owner);
        // Provider: in-flight background calls and live MCP sessions. A run's own calls ended with the run; a pending sign-in with its session (NativeLoginRegistry).
        CancelBackgroundWork(owner);
        var mcpClosed = await WithinStepAsync(mcp.CloseOwnerAsync(owner), cancellationToken);
        await CancelElicitationsAsync(owner, cancellationToken);
        // Channel.
        await channels.AfterDisabledAsync(owner, cancellationToken);
        // Only now the Pod: what ran in it has been told to stop, and the delete is what proves the rest ended.
        if (!await AccountDeniedAsync(owner, cancellationToken)) return null;
        var runtime = await owners.StopForAccountAsync(owner, cancellationToken);
        if (runtime.State != OwnerRuntimeStates.Stopped) return $"runtime_{runtime.State}";
        // A terminal whose close could not be confirmed while its Pod ran can be once the Pod is proved stopped.
        if (!terminalsClosed && !await WithinStepAsync(terminals.CloseOwnerAsync(owner), cancellationToken)) return "terminals_unsettled";
        // Cancelled above, it may still be sending this account's data to a provider. A purge must not begin beside it.
        if (!await WithinStepAsync(workFence.WhenIdle(owner), cancellationToken)) return "background_work_live";
        // No session opened after that close's snapshot: the connection manager refuses a new one for a denied account.
        if (!mcpClosed) return "mcp_closing";
        return await ReadUnsettledWorkAsync(owner, cancellationToken);
    }

    private static async Task<bool> WithinStepAsync(Task<bool> step, CancellationToken cancellationToken)
    {
        try { return await step.WaitAsync(StepBound, cancellationToken); }
        catch (TimeoutException) { return false; }
    }

    private static async Task<bool> WithinStepAsync(Task step, CancellationToken cancellationToken)
    {
        try
        {
            await step.WaitAsync(StepBound, cancellationToken);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    // Under the account row, so this can never cancel work the account started after a reactivation.
    private async Task<int> CancelRunsAsync(Guid owner, CancellationToken cancellationToken)
    {
        var cancelled = new List<RunCancellationMutation>();
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken))
        {
            if (!await LockDeniedAccountAsync(ownerDb, owner, cancellationToken)) return 0;
            var runs = new List<Guid>();
            await using (var active = new NpgsqlCommand(
                "SELECT id FROM runs WHERE owner_user_id=@owner AND status IN ('queued','running') ORDER BY created_at, id LIMIT @batch",
                ownerDb.Connection, ownerDb.Transaction))
            {
                active.Parameters.AddWithValue("owner", owner);
                active.Parameters.AddWithValue("batch", BatchSize);
                await using var reader = await active.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) runs.Add(reader.GetGuid(0));
            }
            foreach (var run in runs)
                if (await RunCancellationPersistence.CancelInTransactionAsync(ownerDb.Connection, ownerDb.Transaction, owner, run,
                        cancellationToken, suppressAutonomousWakes: true) is { } mutation)
                    cancelled.Add(mutation);
            await using (var children = new NpgsqlCommand("""
                UPDATE subagent_tasks SET cancellation_reason=COALESCE(cancellation_reason, 'Its account lost authority to run work.')
                WHERE owner_user_id=@owner AND id=ANY(@runs)
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                children.Parameters.AddWithValue("owner", owner);
                children.Parameters.AddWithValue("runs", runs.ToArray());
                await children.ExecuteNonQueryAsync(cancellationToken);
            }
            // What waits to be sent (the message queue, also one held for a question, and steering not yet delivered)
            // would become the next turn in the commit that ends the run before it, and that turn the next pass's to
            // cancel: a queue of twenty, twenty cancelled turns. It is discarded with the cancellations instead, as
            // these queue no wake: nothing is left that would start work later, so a reactivated account sends nothing
            // stale. After the cancellations, whose row locks keep a request in flight from adding to these runs; every
            // pass repeats it, the last one with no run left. The files such messages held stay staged.
            await using (var waiting = new NpgsqlCommand("""
                DELETE FROM run_steering_requests
                WHERE owner_user_id=@owner AND delivery_status='pending' AND disposition IN ('queued', 'boundary')
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                waiting.Parameters.AddWithValue("owner", owner);
                await waiting.ExecuteNonQueryAsync(cancellationToken);
            }
            await ownerDb.CommitAsync(cancellationToken);
        }
        foreach (var mutation in cancelled)
        {
            if (mutation.StartedAt is not null) runCancellation.Cancel(mutation.RunId);
            broadcaster.NotifyDurableStateChanged(mutation.OwnerUserId, mutation.ConversationId);
        }
        return cancelled.Count;
    }

    // A device job's row stays with DeviceJobSupervisor, which alone can read how it ended. No wake is queued: the conversation
    // is not told anything that would start work later.
    private async Task<int> CancelJobsAsync(Guid owner, CancellationToken cancellationToken)
    {
        var jobs = new List<Guid>();
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken))
        {
            if (!await LockDeniedAccountAsync(ownerDb, owner, cancellationToken)) return 0;
            await using (var command = new NpgsqlCommand("""
                UPDATE exec_jobs SET status='cancelled',
                    completed_at=GREATEST(clock_timestamp(), COALESCE(started_at, created_at)),
                    error=CASE status WHEN 'queued' THEN 'Background command was cancelled before execution.'
                                      ELSE 'Background command was cancelled.' END
                WHERE id IN (SELECT id FROM exec_jobs WHERE owner_user_id=@owner AND status IN ('queued','running') AND device_id IS NULL
                             ORDER BY created_at, id LIMIT @batch)
                  AND owner_user_id=@owner
                RETURNING id, started_at IS NOT NULL;
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                command.Parameters.AddWithValue("owner", owner);
                command.Parameters.AddWithValue("batch", BatchSize);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    jobs.Add(reader.GetGuid(0));
                    // While the UPDATE holds its row lock, as ExecJobStore.CancelAsync: a worker exiting by itself cannot
                    // unregister between the durable cancellation and this signal.
                    if (reader.GetBoolean(1)) jobCancellation.Cancel(reader.GetGuid(0));
                }
            }
            await ownerDb.CommitAsync(cancellationToken);
        }
        foreach (var job in jobs) jobWake.SignalCompleted(job);
        return jobs.Count;
    }

    private async Task CancelElicitationsAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        if (!await LockDeniedAccountAsync(ownerDb, owner, cancellationToken)) return;
        await using var command = new NpgsqlCommand(
            """
            UPDATE mcp_elicitations SET status='cancelled', resolved_at=clock_timestamp() WHERE owner_user_id=@owner AND status='pending';
            UPDATE device_action_confirmations SET status='cancelled', resolved_at=clock_timestamp() WHERE owner_user_id=@owner AND status='pending';
            """,
            ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
    }

    private async Task<bool> AccountDeniedAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT state IN ('disabled','deleting') FROM users WHERE id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<bool> LockDeniedAccountAsync(OwnerTransaction ownerDb, Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT state IN ('disabled','deleting') FROM users WHERE id=@owner FOR KEY SHARE", ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>The first thing still unsettled, or null. Reads rows, so it holds across a restart.</summary>
    internal async Task<string?> ReadUnsettledWorkAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT CASE
                WHEN EXISTS (SELECT 1 FROM runs WHERE owner_user_id=@owner AND status IN ('queued','running')) THEN 'runs_active'
                WHEN EXISTS (SELECT 1 FROM exec_jobs WHERE owner_user_id=@owner AND status IN ('queued','running')) THEN 'jobs_active'
                WHEN EXISTS (SELECT 1 FROM exec_jobs WHERE owner_user_id=@owner AND device_id IS NULL
                             AND started_at IS NOT NULL AND process_settled_at IS NULL) THEN 'job_process_unsettled'
                WHEN EXISTS (SELECT 1 FROM subagent_tasks WHERE owner_user_id=@owner AND settled_at IS NULL) THEN 'subagents_unsettled'
                WHEN EXISTS (SELECT 1 FROM companion_device_calls WHERE owner_user_id=@owner
                             AND (state='started' OR (state='accepted' AND admission_expires_at > clock_timestamp()))) THEN 'device_calls_active'
                WHEN EXISTS (SELECT 1 FROM channel_outbox WHERE owner_user_id=@owner AND status='sending') THEN 'channel_sending'
                WHEN EXISTS (SELECT 1 FROM channel_voice_outbox WHERE owner_user_id=@owner AND status='playing') THEN 'voice_playing'
            END;
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    // Moves on from settlement; the next step of a deletion runs in this same visit.
    private async Task<string> RecordSettledAsync(Claim claim, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE account_lifecycle_settlements
            SET phase=CASE kind WHEN 'delete' THEN 'purging' ELSE 'settled' END, settled_at=clock_timestamp(),
                blocker=NULL, updated_at=clock_timestamp(), retry_at=CASE kind WHEN 'delete' THEN retry_at END
            WHERE user_id=@id AND phase='settling'
            RETURNING phase;
            """, connection);
        command.Parameters.AddWithValue("id", claim.Owner);
        // A reactivation removed the row meanwhile: nothing further is owed.
        return await command.ExecuteScalarAsync(cancellationToken) as string ?? "settled";
    }

    // On its own connection and with no caller token: a pass cut short by its deadline still has to say so. Best effort: if the
    // database cannot take it either, the claim's lease already holds the row back, and it is retried when that passes.
    private async Task RecordBlockedAsync(Claim claim, string blocker)
    {
        var delay = TimeSpan.FromSeconds(15 * Math.Pow(2, Math.Min(claim.Attempts, 8)));
        if (delay > MaximumRetryDelay) delay = MaximumRetryDelay;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var connection = await SystemDb.OpenAsync(_connectionString, deadline.Token);
            await using var command = new NpgsqlCommand("""
                UPDATE account_lifecycle_settlements SET blocker=left(@blocker, 64), retry_at=clock_timestamp()+@delay, updated_at=clock_timestamp()
                WHERE user_id=@id AND phase<>'completed' AND phase<>'settled'
                """, connection);
            command.Parameters.AddWithValue("id", claim.Owner);
            command.Parameters.AddWithValue("blocker", blocker);
            command.Parameters.AddWithValue("delay", delay);
            await command.ExecuteNonQueryAsync(deadline.Token);
        }
        catch (Exception failure)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Account {AccountId}'s blocker {Blocker} could not be recorded; it is retried after its lease.", claim.Owner, blocker);
        }
    }

    private static string BlockerOf(Exception failure) => failure switch
    {
        OperationCanceledException => "settlement_timed_out",
        NpgsqlException or TimeoutException => "database_unavailable",
        OwnerRuntimeUnavailableException { Code: OwnerRuntimeUnavailableException.StorageUnavailable } => "storage_unavailable",
        OwnerRuntimeUnavailableException => "runtime_unavailable",
        IOException or UnauthorizedAccessException => "storage_unavailable",
        HttpRequestException or InvalidDataException or System.Text.Json.JsonException => "kubernetes_unavailable",
        _ => "settlement_failed"
    };

    // Everything but a stopping host: a failure must keep the account denied and the record open, never stop the worker.
    private static bool IsRetryable(Exception failure) => failure is NpgsqlException or TimeoutException or OperationCanceledException
        or OwnerRuntimeUnavailableException or IOException or UnauthorizedAccessException or HttpRequestException
        or InvalidOperationException or CodingConflictException or ProjectStorageOfflineException or StorageHelperException
        // What KubernetesApiClient throws for an answer it cannot read.
        or InvalidDataException or System.Text.Json.JsonException;
}

/// <summary>Resumes settlement and purge, and sweeps expired authentication records.</summary>
internal sealed class AccountLifecycleWorker(
    AccountLifecycle lifecycle,
    AccountStore accounts,
    IOwnerNativeStateRetirement nativeState,
    IConfiguration configuration,
    AccountLifecycleWakeSignal wake,
    DatabaseInitializationReadiness readiness,
    TimeProvider time,
    ILogger<AccountLifecycleWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan PassInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        var nextSweep = time.GetUtcNow();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await lifecycle.RunPassAsync(stoppingToken);
                    if (time.GetUtcNow() >= nextSweep)
                    {
                        await accounts.SweepExpiredCredentialStateAsync(stoppingToken);
                        await SweepNativeSessionsAsync(stoppingToken);
                        nextSweep = time.GetUtcNow() + SweepInterval;
                    }
                }
                // Only shutdown ends this loop: it is every account's settlement, purge and credential retention.
                catch (Exception failure) when (failure is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    if (failure is NpgsqlException or TimeoutException)
                    {
                        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure, "Account lifecycle maintenance failed; retrying.");
                    }
                    else if (logger.IsEnabled(LogLevel.Error))
                        logger.LogError(failure, "Account lifecycle maintenance failed unexpectedly, which is a defect; retrying.");
                }
                await wake.WaitAsync(PassInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    // Every account in any state, as retention does; one that cannot be swept now is left to the next pass.
    private async Task SweepNativeSessionsAsync(CancellationToken cancellationToken)
    {
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        foreach (var owner in await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken))
        {
            try { await nativeState.SweepNativeSessionsAsync(owner, cancellationToken); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure, "Native session retention for account {AccountId} failed; it runs again next pass.", owner);
            }
        }
    }
}
