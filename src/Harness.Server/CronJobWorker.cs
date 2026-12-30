internal sealed class CronJobWorker(
    CronJobStore store,
    HeartbeatAdmission heartbeats,
    CronJobWakeSignal wakeSignal,
    RunWorkerWakeSignal runWorkerWakeSignal,
    RunCancellationCoordinator cancellationCoordinator,
    AssistantDeltaBroadcaster deltaBroadcaster,
    DatabaseInitializationReadiness readiness,
    TimeProvider timeProvider,
    ILogger<CronJobWorker> logger) : BackgroundService
{
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    // Per owner, each sweep: every due owner is visited, so one owner's backlog cannot hold back another's.
    private const int MaximumActionsPerOwner = 64;

    // Owners whose last action failed: it may have committed the cancellation of a run at its deadline without this worker
    // learning of it.
    private readonly HashSet<Guid> _unconfirmed = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                // Schedules, queued runs and deadlines are durable, and each action commits or rolls back whole. Ending the
                // worker would stop the server, and every active run with it, for a deadlock or a lost connection.
                var progressed = false;
                var failed = false;
                OwnerSchedule? schedule = null;
                try
                {
                    foreach (var owner in _unconfirmed.ToArray()) await RepeatCancellationsAsync(owner, stoppingToken);
                    schedule = await store.ReadScheduleAsync(timeProvider.GetUtcNow().UtcDateTime, FallbackInterval, stoppingToken);
                }
                catch (Exception exception) when (DatabaseFailure.IsTransient(exception))
                {
                    failed = true;
                    LogRetry(exception);
                }
                foreach (var scheduleOwner in schedule?.DueOwners ?? [])
                    try
                    {
                        progressed |= await SweepOwnerAsync(scheduleOwner, stoppingToken);
                    }
                    catch (Exception exception) when (DatabaseFailure.IsTransient(exception))
                    {
                        failed = true;
                        _unconfirmed.Add(scheduleOwner);
                        LogRetry(exception);
                    }

                if (failed)
                    await Task.Delay(RetryInterval, timeProvider, stoppingToken);
                else if (!progressed && schedule!.Delay > TimeSpan.Zero)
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

    private async Task<bool> SweepOwnerAsync(Guid scheduleOwner, CancellationToken stoppingToken)
    {
        var progressed = false;
        // The jobs first: asking a heartbeat's provider for room can take a moment.
        IReadOnlyDictionary<Guid, bool>? checkedHeartbeats = null;
        for (var actionIndex = 0; actionIndex < MaximumActionsPerOwner; actionIndex++)
        {
            var action = await store.ProcessOneAsync(scheduleOwner, timeProvider.GetUtcNow().UtcDateTime, stoppingToken, checkedHeartbeats);
            if (!action.Progressed)
            {
                if (checkedHeartbeats is not null) break;
                checkedHeartbeats = await heartbeats.CheckDueAsync(scheduleOwner, timeProvider.GetUtcNow().UtcDateTime, stoppingToken);
                if (checkedHeartbeats.Count == 0) break;
                continue;
            }
            progressed = true;
            if (action.QueuedRunId is not null)
            {
                runWorkerWakeSignal.Signal();
                // The queued run and its prompt message are a durable change of the conversation.
                if (action.OwnerUserId is Guid queuedOwner && action.ConversationId is Guid queuedConversation)
                    deltaBroadcaster.NotifyDurableStateChanged(queuedOwner, queuedConversation);
            }
            if (action is { CancelledRunId: { } cancelledRun, OwnerUserId: { } owner, ConversationId: { } conversation })
                StopRun(owner, conversation, cancelledRun);
        }
        return progressed;
    }

    // A recorded deadline makes no later sweep select its run, so one whose commit was not confirmed is stopped here. Stopping a
    // run twice changes nothing, and a queued run needs no repeat: the run worker finds it by itself.
    private async Task RepeatCancellationsAsync(Guid owner, CancellationToken stoppingToken)
    {
        foreach (var (run, conversation) in await store.TimedOutActiveRunsAsync(owner, stoppingToken)) StopRun(owner, conversation, run);
        _unconfirmed.Remove(owner);
    }

    private void StopRun(Guid owner, Guid conversation, Guid run)
    {
        cancellationCoordinator.Cancel(run);
        deltaBroadcaster.NotifyDurableStateChanged(owner, conversation);
    }

    private void LogRetry(Exception exception)
    {
        if (logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning(exception, "Cron schedule storage is unavailable; due jobs remain pending and are retried");
    }
}
