// Background work must not see pre-recovery tool/job states as current evidence. Server scope and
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
