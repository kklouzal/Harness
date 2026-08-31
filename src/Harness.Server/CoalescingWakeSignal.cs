internal abstract class CoalescingWakeSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);

    internal void Signal()
    {
        try
        {
            _pending.Release();
        }
        catch (SemaphoreFullException)
        {
            // One pending wakeup is enough; durable state remains authoritative.
        }
    }

    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _pending.WaitAsync(timeout, cancellationToken);

    public void Dispose() => _pending.Dispose();
}
