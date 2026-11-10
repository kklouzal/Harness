using Npgsql;

// Advisory and coalesced: the team_members, subagent_tasks and runs rows remain authoritative. Producers signal after their commit.
internal sealed class SubagentWakeSignal : CoalescingWakeSignal;

/// <summary>
/// Settles, cancels, reports and retires subagent members (SubagentStore.ReconcileAsync). While an activation is
/// outstanding (unreported), or a child's job notice still waits to be routed, the pass repeats every
/// <see cref="SubagentStore.ActiveInterval"/>: the changes that then make work available (parent and child run terminal
/// transitions on every path, scope epoch changes, the activation time limit) are many, and some are trigger-written.
/// Otherwise it sleeps until the earliest member retirement, at most the idle fallback. Producers of new work signal
/// after their commit: a delegation, a job notice left in a child's conversation, settlement and cleanup records, the
/// settings. The idle fallback covers changes made outside this process.
/// </summary>
internal sealed class SubagentWorker(SubagentStore store, DatabaseInitializationReadiness database,
    ServerRecoveryReadiness runtime, ILogger<SubagentWorker> logger, SubagentWakeSignal wake) : BackgroundService
{
    internal TimeSpan IdleFallback { get; set; } = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await database.WaitAsync(stoppingToken);
            await runtime.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                // A failed pass proves nothing idle, so it keeps the active interval.
                TimeSpan? next = SubagentStore.ActiveInterval;
                try { next = await store.ReconcileAsync(stoppingToken); }
                catch (Exception exception) when (exception is NpgsqlException { IsTransient: true } or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Subagent reconciliation storage is unavailable; durable results remain pending");
                }
                await wake.WaitAsync(next is { } due && due < IdleFallback ? due : IdleFallback, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
