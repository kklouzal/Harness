using Npgsql;

// Background observation must not see pre-recovery tool/job states as current evidence. Server scope and
// database only: stopped owners are healthy, so nothing here waits for any runtime. Each generation's own
// recovery (OwnerGenerationRecovery) happens at that generation's admission.
internal sealed class ServerRecoveryReadiness
{
    private readonly TaskCompletionSource runs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource jobs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task WaitAsync(CancellationToken token) => Task.WhenAll(runs.Task, jobs.Task).WaitAsync(token);
    internal void MarkRunsRecovered() => runs.TrySetResult();
    internal void MarkJobsRecovered() => jobs.TrySetResult();
    internal void MarkFailed(Exception exception)
    {
        runs.TrySetException(exception);
        jobs.TrySetException(exception);
    }
}

internal sealed record GoalLedgerPendingWork(Guid Owner, Guid Conversation, Guid Scope,
    long Generation, long Progress);

// Advisory and coalesced: goal_ledgers generations remain authoritative. Producers signal after their commit.
internal sealed class GoalLedgerWakeSignal : CoalescingWakeSignal;

internal sealed class GoalLedgerPendingWorker(
    IConfiguration configuration,
    DatabaseInitializationReadiness databaseReadiness,
    ServerRecoveryReadiness runtimeReadiness,
    GoalLedgerObserver observer,
    TimeProvider timeProvider,
    ILogger<GoalLedgerPendingWorker> logger,
    IProviderRegistryReader? providerRegistry = null,
    BackgroundProviderLoadGate? loadGate = null,
    OwnerWorkFence? ownerWork = null,
    GoalLedgerWakeSignal? wake = null) : BackgroundService
{
    // The cadence while evidence waits only for its conversation's active run to end, and while observation is
    // disabled; also the least spacing of signalled passes (CoalescingWakeSignal.WaitIdleAsync).
    internal static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(2);
    // Otherwise new evidence comes from a signalled producer: conversation changes (DurableConversationChangeSignals)
    // and global provider and runtime-setting retries (ProviderMaintenanceWorker). This bounds the rest: owner-provider and
    // conversation-model edits that re-arm held evidence, and changes made outside this process.
    internal TimeSpan IdleFallback { get; set; } = TimeSpan.FromSeconds(60);
    private readonly GoalLedgerWakeSignal wakeSignal = wake ?? new();
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    // Cursors provide fair rotation without a second durable queue: across owners, then across
    // each owner's scopes (at most one entry per account). Generations remain authoritative;
    // restart can safely begin the rotation again. One worker loop uses both.
    private readonly OwnerRotation ownerRotation = new();
    private readonly Dictionary<Guid, Guid> afterScopes = [];
    // A selection this pass waited for provider load; the loop rechecks later.
    private bool loadDeferred;
    // This pass found evidence that waits only for a queued or running run in its conversation. Run terminal
    // transitions happen on many paths (the run worker, cancellation APIs, cron, skill withdrawal triggers), so
    // such evidence keeps the active interval instead of a signal from each of them.
    private bool runBlocked;
    // Observation was disabled at this pass; enabling it is a runtime-settings read, rechecked at the active interval.
    private bool observerDisabled;
    // An owner's scan this pass started after its cursor and found nothing: the scopes before the cursor (one deferred
    // by provider load or a storage failure, say) are rescanned at the active interval, as they were by the 2 s poll.
    private bool rotationWrapped;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await databaseReadiness.WaitAsync(stoppingToken);
            await runtimeReadiness.WaitAsync(stoppingToken);
            var failureDelay = TimeSpan.FromSeconds(2);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var progressed = await ProcessOneAsync(stoppingToken);
                    failureDelay = TimeSpan.FromSeconds(2);
                    if (progressed) await Task.Yield();
                    else if (loadDeferred) await Task.Delay(BackgroundProviderLoadGate.RecheckDelay, timeProvider, stoppingToken);
                    else await wakeSignal.WaitIdleAsync(runBlocked || observerDisabled || rotationWrapped ? ActiveInterval : IdleFallback,
                        ActiveInterval, timeProvider, stoppingToken);
                }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Goal ledger pending observation storage is unavailable; durable work remains pending");
                    await Task.Delay(failureDelay, timeProvider, stoppingToken);
                    failureDelay = TimeSpan.FromSeconds(Math.Min(30, failureDelay.TotalSeconds * 2));
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task<bool> ProcessOneAsync(CancellationToken token)
    {
        loadDeferred = false;
        runBlocked = false;
        rotationWrapped = false;
        observerDisabled = !await observer.EnabledAsync(token);
        if (observerDisabled) return false;
        var owners = await AccountDirectory.OwnersWithGoalEvidenceAsync(connectionString, token);
        // An owner with no observable evidence has nothing before its cursor either.
        foreach (var idle in afterScopes.Keys.Except(owners).ToArray()) afterScopes.Remove(idle);
        foreach (var owner in ownerRotation.Order(owners))
        {
            var after = afterScopes.GetValueOrDefault(owner);
            var (work, blocked) = await ReadPendingAsync(connectionString, owner, after, token);
            runBlocked |= blocked;
            if (work is null)
            {
                rotationWrapped |= after != Guid.Empty;
                afterScopes.Remove(owner);
                continue;
            }
            afterScopes[owner] = work.Scope;
            ownerRotation.Served(owner);
            OwnerWorkFence.Scope? fenced = null;
            try
            {
                // Ends with the account's authority as well as its own time (spec 16.3), and starts only while the account has it.
                fenced = ownerWork is null ? null : await ownerWork.EnterActiveAsync(work.Owner, token);
                var authority = fenced?.Token ?? token;
                // Idle-conversation observation is discretionary: its durable evidence stays
                // pending while the provider is busy. Run-time observation is not gated. One
                // owner's busy provider defers only that owner's work.
                if (loadGate is not null && providerRegistry is not null
                    && await providerRegistry.GetDefaultGoalLedgerAsync(work.Owner, authority) is { Enabled: true } provider
                    && !await loadGate.TryAdmitAsync(provider, BackgroundProviderWorkload.GoalLedger, authority))
                {
                    loadDeferred = true;
                    continue;
                }
                await observer.ObservePendingAsync(work, authority);
            }
            catch (GoalLedgerAdmissionDeferredException)
            {
                // Foreground work arrived after selection; durable evidence stays
                // eligible, without converting normal deferral into a failed hold.
            }
            catch (OperationCanceledException exception) when (!token.IsCancellationRequested
                && (exception is OwnerWorkRefusedException || fenced?.Token.IsCancellationRequested == true))
            {
                // The account lost its authority, before this began or while it ran. The observer recorded the
                // cancellation it owes; nothing else is this worker's to do, and it must not stop the worker.
            }
            finally
            {
                fenced?.Dispose();
            }
            return true;
        }
        return false;
    }

    // Alias scope (execution_scopes) and ledger (goal_ledgers): evidence an observation may take up, except that its
    // conversation may still have an active run. Without the owner it also lists the owners a pass visits
    // (harness_owners_with_goal_evidence, SystemProjections).
    internal static readonly string ObservableEvidenceSql = $"""
        scope.kind<>'legacy_unknown'
            AND NOT EXISTS(SELECT 1 FROM subagent_tasks WHERE child_conversation_id=scope.conversation_id)
            AND ledger.dirty_generation>ledger.observed_generation
            AND ledger.failed_generation<ledger.dirty_generation
            AND NOT EXISTS (SELECT 1 FROM cron_jobs j
                WHERE j.conversation_id=scope.conversation_id
                    AND j.owner_user_id=scope.owner_user_id
                    AND {CronJobStore.FinishedOneShotSql})
        """;
    private static readonly string ObservableSql = "scope.owner_user_id=@owner AND " + ObservableEvidenceSql;
    private const string ActiveRunSql = "EXISTS(SELECT 1 FROM runs r WHERE r.conversation_id=scope.conversation_id AND r.status IN ('queued','running'))";

    /// <summary>
    /// The owner's next observable scope after <paramref name="afterScope"/>, and whether any of the owner's observable
    /// evidence waits for an active run (one batch, one round trip).
    /// </summary>
    internal static async Task<(GoalLedgerPendingWork? Work, bool RunBlocked)> ReadPendingAsync(string connectionString,
        Guid ownerUserId, Guid afterScope, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
        await using var batch = new NpgsqlBatch(ownerDb.Connection, ownerDb.Transaction);
        var pending = new NpgsqlBatchCommand($"""
            SELECT scope.owner_user_id,scope.conversation_id,scope.id,
                ledger.dirty_generation,ledger.progress_revision
            FROM goal_ledgers ledger
            JOIN execution_scopes scope ON scope.id=ledger.scope_id
            WHERE {ObservableSql} AND scope.id>@after AND NOT {ActiveRunSql}
            ORDER BY scope.id LIMIT 1;
            """);
        pending.Parameters.AddWithValue("owner", ownerUserId);
        pending.Parameters.AddWithValue("after", afterScope);
        batch.BatchCommands.Add(pending);
        var blocked = new NpgsqlBatchCommand($"""
            SELECT EXISTS(SELECT 1 FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                WHERE {ObservableSql} AND {ActiveRunSql});
            """);
        blocked.Parameters.AddWithValue("owner", ownerUserId);
        batch.BatchCommands.Add(blocked);
        await using var reader = await batch.ExecuteReaderAsync(token);
        GoalLedgerPendingWork? work = await reader.ReadAsync(token)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
        await reader.NextResultAsync(token);
        await reader.ReadAsync(token);
        return (work, reader.GetBoolean(0));
    }
}
