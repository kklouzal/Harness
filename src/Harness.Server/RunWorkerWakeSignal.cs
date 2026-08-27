internal sealed class RunWorkerWakeSignal : IDisposable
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
            // One pending wakeup is enough; the database remains the source of truth.
        }
    }

    internal Task<bool> WaitAsync(TimeSpan fallbackInterval, CancellationToken cancellationToken) =>
        _pending.WaitAsync(fallbackInterval, cancellationToken);

    public void Dispose() => _pending.Dispose();
}
