using System.Runtime.ExceptionServices;

// Policy owners pass a stable snapshot of their admitted work and retain its
// resources through this join. Cancellation requests are not completion proof.
// If cancellation may already have begun elsewhere, that first cancellation
// task belongs in the snapshot: a repeated CTS.CancelAsync is not its receipt.
internal static class OwnedTaskSettlement
{
    internal static async Task CancelAndJoinAsync(CancellationTokenSource lifetime,
        IEnumerable<Task> owned, Exception? primaryFailure = null)
    {
        var tasks = owned.ToArray();
        Task cancellation;
        try { cancellation = lifetime.CancelAsync(); }
        catch (Exception failure) { cancellation = Task.FromException(failure); }
        var joined = Task.WhenAll(tasks.Append(cancellation));
        Exception? cancelled = null;
        try { await joined; }
        catch (OperationCanceledException failure) when (joined.IsCanceled) { cancelled = failure; }
        catch (Exception) when (joined.IsFaulted)
        {
            // Every input settled; preserve the complete failure set, not just
            // the one exception chosen by the awaiter.
        }
        var failures = new List<Exception>();
        if (primaryFailure is not null) failures.Add(primaryFailure);
        if (joined.Exception is { } failureSet)
            foreach (var failure in failureSet.InnerExceptions)
                if (!failures.Any(existing => ReferenceEquals(existing, failure))) failures.Add(failure);
        if (cancelled is not null) failures.Add(cancelled);
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1)
            throw new AggregateException("Owned operation and task settlement failed; every admitted task was joined.", failures);
    }
}
