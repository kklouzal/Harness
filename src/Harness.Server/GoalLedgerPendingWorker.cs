using Npgsql;

// Background observation must not see pre-recovery tool/job states as current evidence.
internal sealed class RuntimeRecoveryReadiness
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
    RuntimeRecoveryReadiness runtimeReadiness,
    GoalLedgerObserver observer,
    TimeProvider timeProvider,
    ILogger<GoalLedgerPendingWorker> logger) : BackgroundService
{
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    // A cursor provides fair rotation without a second durable queue. Generations
    // remain authoritative; restart can safely begin the rotation again.
    private Guid afterScope;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!observer.Enabled) return;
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
                    else await Task.Delay(TimeSpan.FromSeconds(2), timeProvider, stoppingToken);
                }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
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
        if (!observer.Enabled) return false;
        var work = await ReadPendingAsync(connectionString, afterScope, token);
        if (work is null)
        {
            afterScope = Guid.Empty;
            return false;
        }
        afterScope = work.Scope;
        await observer.ObserveScopeAsync(work.Owner, work.Conversation, work.Scope, token, failClosed: false);
        await HoldFailedAdmissionAsync(connectionString, work, token);
        return true;
    }

    internal static async Task<GoalLedgerPendingWork?> ReadPendingAsync(string connectionString,
        Guid afterScope, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT scope.owner_user_id,scope.conversation_id,scope.id,
                ledger.dirty_generation,ledger.progress_revision
            FROM goal_ledgers ledger
            JOIN execution_scopes scope ON scope.id=ledger.scope_id
            WHERE scope.id>@after AND scope.kind<>'legacy_unknown'
                AND ledger.dirty_generation>ledger.observed_generation
                AND ledger.failed_generation<ledger.dirty_generation
                AND NOT EXISTS(SELECT 1 FROM runs r WHERE r.conversation_id=scope.conversation_id
                    AND r.status IN ('queued','running'))
            ORDER BY scope.id LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("after", afterScope);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    internal static async Task HoldFailedAdmissionAsync(string connectionString,
        GoalLedgerPendingWork work, CancellationToken token)
    {
        // Persisted attempts settle their own failure atomically. This fallback
        // also bounds deterministic admission failures before an attempt exists.
        // Partial progress/new evidence stay eligible; already settled holds do no work.
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE goal_ledgers ledger SET failed_generation=@generation
            FROM execution_scopes scope
            WHERE ledger.scope_id=@scope AND scope.id=ledger.scope_id
                AND scope.owner_user_id=@owner AND scope.conversation_id=@conversation
                AND ledger.dirty_generation=@generation AND ledger.observed_generation<@generation
                AND ledger.progress_revision=@progress AND ledger.failed_generation<@generation
                AND NOT EXISTS(SELECT 1 FROM runs r WHERE r.conversation_id=scope.conversation_id
                    AND r.status IN ('queued','running'));
            """, connection);
        command.Parameters.AddWithValue("scope", work.Scope);
        command.Parameters.AddWithValue("owner", work.Owner);
        command.Parameters.AddWithValue("conversation", work.Conversation);
        command.Parameters.AddWithValue("generation", work.Generation);
        command.Parameters.AddWithValue("progress", work.Progress);
        await command.ExecuteNonQueryAsync(token);
    }
}
