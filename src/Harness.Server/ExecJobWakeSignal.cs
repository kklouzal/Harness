internal sealed class ExecJobWakeSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);
    internal void Signal()
    {
        try { _pending.Release(); }
        catch (SemaphoreFullException) { }
    }
    internal Task<bool> WaitAsync(TimeSpan interval, CancellationToken token) =>
        _pending.WaitAsync(interval, token);

    public void Dispose() => _pending.Dispose();
}
