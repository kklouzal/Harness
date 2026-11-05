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

internal sealed class GoalLedgerPendingWorker(
    IConfiguration configuration,
    DatabaseInitializationReadiness databaseReadiness,
    ServerRecoveryReadiness runtimeReadiness,
    GoalLedgerObserver observer,
    TimeProvider timeProvider,
    ILogger<GoalLedgerPendingWorker> logger,
    IProviderRegistryReader? providerRegistry = null,
    BackgroundProviderLoadGate? loadGate = null,
    OwnerWorkFence? ownerWork = null) : BackgroundService
{
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    // Cursors provide fair rotation without a second durable queue: across owners, then across
    // each owner's scopes (at most one entry per account). Generations remain authoritative;
    // restart can safely begin the rotation again. One worker loop uses both.
    private readonly OwnerRotation ownerRotation = new();
    private readonly Dictionary<Guid, Guid> afterScopes = [];
    // A selection this pass waited for provider load; the loop rechecks later.
    private bool loadDeferred;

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
                    else await Task.Delay(loadDeferred ? BackgroundProviderLoadGate.RecheckDelay
                        : TimeSpan.FromSeconds(2), timeProvider, stoppingToken);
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
        if (!await observer.EnabledAsync(token)) return false;
        foreach (var owner in ownerRotation.Order(await AccountDirectory.ActiveOwnersAsync(connectionString, token)))
        {
            var work = await ReadPendingAsync(connectionString, owner, afterScopes.GetValueOrDefault(owner), token);
            if (work is null)
            {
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

    internal static async Task<GoalLedgerPendingWork?> ReadPendingAsync(string connectionString,
        Guid ownerUserId, Guid afterScope, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($$"""
            SELECT scope.owner_user_id,scope.conversation_id,scope.id,
                ledger.dirty_generation,ledger.progress_revision
            FROM goal_ledgers ledger
            JOIN execution_scopes scope ON scope.id=ledger.scope_id
            WHERE scope.owner_user_id=@owner AND scope.id>@after AND scope.kind<>'legacy_unknown'
                AND NOT EXISTS(SELECT 1 FROM subagent_tasks WHERE child_conversation_id=scope.conversation_id)
                AND ledger.dirty_generation>ledger.observed_generation
                AND ledger.failed_generation<ledger.dirty_generation
                AND NOT EXISTS (SELECT 1 FROM cron_jobs j
                    WHERE j.conversation_id=scope.conversation_id
                        AND j.owner_user_id=scope.owner_user_id
                        AND {{CronJobStore.FinishedOneShotSql}})
                AND NOT EXISTS(SELECT 1 FROM runs r WHERE r.conversation_id=scope.conversation_id
                    AND r.status IN ('queued','running'))
            ORDER BY scope.id LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("after", afterScope);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }
}
