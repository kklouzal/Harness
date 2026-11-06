using Npgsql;

// Advisory and coalesced: the subagent_tasks and runs rows remain authoritative. Producers signal after their commit.
internal sealed class SubagentWakeSignal : CoalescingWakeSignal;

/// <summary>
/// Settles, cancels and reports subagent children (SubagentStore.ReconcileAsync). While a child is outstanding
/// (unreported), or a child's job notice still waits to be routed, the pass repeats every <see cref="ActiveInterval"/>
/// as it always has: the changes that then make work available (parent and child run terminal transitions on every
/// path, scope epoch changes, the one-hour lifetime) are many, and some are trigger-written. With nothing outstanding
/// only two producers can create work, and both signal after their commit: a new delegation (SubagentStore.CreateAsync)
/// and a job notice left in a child's conversation (ConversationWakeStore.EnqueueExecCompletionAsync). Settlement and
/// cleanup records signal too, so a finished child is reported at once. The idle fallback covers changes made outside
/// this process.
/// </summary>
internal sealed class SubagentWorker(SubagentStore store, DatabaseInitializationReadiness database,
    ServerRecoveryReadiness runtime, ILogger<SubagentWorker> logger, SubagentWakeSignal wake) : BackgroundService
{
    internal static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(2);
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
                var active = true;
                try { active = await store.ReconcileAsync(stoppingToken); }
                catch (Exception exception) when (exception is NpgsqlException { IsTransient: true } or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Subagent reconciliation storage is unavailable; durable results remain pending");
                }
                await wake.WaitAsync(active ? ActiveInterval : IdleFallback, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
