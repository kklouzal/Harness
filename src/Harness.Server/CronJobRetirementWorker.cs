// Native cleanup has its own owner: it must never hold up the scheduler's run
// admission or max-duration cancellation. Durable jobs remain the work queue.
internal sealed class CronJobRetirementWorker(
    CronJobStore store,
    CronJobWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    TimeProvider timeProvider,
    ILogger<CronJobRetirementWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(30);
    internal const int MaximumActionsPerSweep = 256;

    /// <summary>Actions in one sweep before it yields; tests use a small batch to cross the boundary cheaply.</summary>
    internal int ActionsPerSweep { get; init; } = MaximumActionsPerSweep;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            CronRetirementCursor? cursor = null;
            var passStartedUtc = timeProvider.GetUtcNow().UtcDateTime;
            var deferredInPass = false;
            var recoveries = store.SnapshotRetirementRecoveries();
            var recoveryIndex = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                var exhausted = true;
                for (var actionIndex = 0; actionIndex < ActionsPerSweep; actionIndex++)
                {
                    if (recoveryIndex < recoveries.Count)
                    {
                        // Old native ownership must settle even if new input or
                        // a missing job removed canonical retirement eligibility.
                        var recovery = recoveries[recoveryIndex++];
                        try
                        {
                            deferredInPass |= await store.RecoverRetirementAsync(recovery, stoppingToken) != CronMutationStatus.Succeeded;
                        }
                        catch (Exception exception) when (DatabaseFailure.IsTransient(exception))
                        {
                            deferredInPass = true;
                            LogRetry(exception);
                        }
                        continue;
                    }
                    CronRetirementAttempt? attempt;
                    try
                    {
                        attempt = await store.RetireNextOneShotAsync(cursor,
                            passStartedUtc.AddDays(-CronJobStore.FinishedOneShotDays), stoppingToken);
                    }
                    catch (Exception exception) when (DatabaseFailure.IsTransient(exception))
                    {
                        // No job was selected, so this pass ends here as a failed one; the next starts over.
                        attempt = null;
                        deferredInPass = true;
                        LogRetry(exception);
                    }
                    if (attempt is null)
                    {
                        exhausted = false;
                        break;
                    }
                    // Failure must not reselect the same first job or prevent a
                    // later eligible job from getting its independent attempt.
                    cursor = attempt.Cursor;
                    deferredInPass |= attempt.Outcome != CronMutationStatus.Succeeded;
                    if (attempt.Failure is { } failure) LogRetry(failure);
                }
                if (exhausted)
                {
                    await Task.Yield();
                    continue;
                }

                if (deferredInPass)
                {
                    // A relative timer is independent of UTC edits. Unrelated
                    // wakeups cannot shorten or restart this failed-pass delay.
                    await Task.Delay(FallbackInterval, timeProvider, stoppingToken);
                }
                else
                    await wakeSignal.WaitRetirementAsync(FallbackInterval, stoppingToken);
                cursor = null;
                passStartedUtc = timeProvider.GetUtcNow().UtcDateTime;
                deferredInPass = false;
                recoveries = store.SnapshotRetirementRecoveries();
                recoveryIndex = 0;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Not filtered on the exception's token: a connection open cancelled by this one reports its own linked token.
            // The store retains any unconfirmed native cleanup under its lease.
        }
        catch (Exception failure)
        {
            if (logger.IsEnabled(LogLevel.Critical))
                logger.LogCritical(failure, "Automatic one-shot retirement stopped unexpectedly; retained jobs require inspection");
            throw;
        }
    }

    // Ending the worker would stop the server, and every active run with it, for a deadlock or a lost connection. Jobs are
    // durable: one whose deletion rolled back is selected again by the next pass, and one whose deletion committed is gone.
    private void LogRetry(Exception exception)
    {
        if (logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning(exception, "One-shot retirement storage is unavailable; finished jobs remain and are retried");
    }
}
