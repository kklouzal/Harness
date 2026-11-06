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
    // Per owner, each sweep: every due owner is visited, so one owner's backlog cannot hold back another's.
    private const int MaximumActionsPerOwner = 64;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var schedule = await store.ReadScheduleAsync(
                    timeProvider.GetUtcNow().UtcDateTime,
                    FallbackInterval,
                    stoppingToken);
                var progressed = false;
                foreach (var scheduleOwner in schedule.DueOwners)
                    for (var actionIndex = 0;
                         actionIndex < MaximumActionsPerOwner;
                         actionIndex++)
                    {
                        var action = await store.ProcessOneAsync(
                            scheduleOwner, timeProvider.GetUtcNow().UtcDateTime, stoppingToken);
                        if (!action.Progressed) break;
                        progressed = true;
                        if (action.QueuedRunId is not null)
                        {
                            runWorkerWakeSignal.Signal();
                            // The queued run and its prompt message are a durable change of the conversation.
                            if (action.OwnerUserId is Guid queuedOwner && action.ConversationId is Guid queuedConversation)
                                deltaBroadcaster.NotifyDurableStateChanged(queuedOwner, queuedConversation);
                        }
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

                if (progressed)
                {
                    await Task.Yield();
                    continue;
                }
                if (schedule.Delay > TimeSpan.Zero)
                    await wakeSignal.WaitAsync(schedule.Delay, stoppingToken);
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
