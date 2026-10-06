internal sealed class CronJobWorker(
    CronJobStore store,
    CronJobWakeSignal wakeSignal,
    RunWorkerWakeSignal runWorkerWakeSignal,
    RunCancellationCoordinator cancellationCoordinator,
    AssistantDeltaBroadcaster deltaBroadcaster,
    DatabaseInitializationReadiness readiness,
    TimeProvider timeProvider,
    ILogger<CronJobWorker> logger) : BackgroundService
{
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(30);
    private const int MaximumActionsPerSweep = 256;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var exhausted = true;
                for (var actionIndex = 0;
                     actionIndex < MaximumActionsPerSweep;
                     actionIndex++)
                {
                    var action = await store.ProcessOneAsync(
                        timeProvider.GetUtcNow().UtcDateTime, stoppingToken);
                    if (!action.Progressed)
                    {
                        exhausted = false;
                        break;
                    }
                    if (action.QueuedRunId is not null)
                        runWorkerWakeSignal.Signal();
                    if (action.CancelledRunId is Guid cancelledRunId)
                    {
                        cancellationCoordinator.Cancel(cancelledRunId);
                        if (action.OwnerUserId is Guid ownerUserId
                            && action.ConversationId is Guid conversationId)
                        {
                            deltaBroadcaster.NotifyDurableStateChanged(
                                ownerUserId, conversationId);
                        }
                    }
                }

                if (exhausted)
                {
                    await Task.Yield();
                    continue;
                }
                var delay = await store.NextWakeDelayAsync(
                    timeProvider.GetUtcNow().UtcDateTime,
                    FallbackInterval,
                    stoppingToken);
                if (delay > TimeSpan.Zero)
                    await wakeSignal.WaitAsync(delay, stoppingToken);
                else
                    await Task.Yield();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal hosted-service shutdown.
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Critical)) logger.LogCritical(exception, "Cron scheduler stopped unexpectedly");
            throw;
        }
    }
}
