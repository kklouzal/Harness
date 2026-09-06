using System.Threading.Channels;

// A run owns this worker and joins it before its observer dependencies are released.
// Notifications are hints; the durable ledger cursor owns evidence coverage.
internal sealed class GoalLedgerRefreshSession : IAsyncDisposable
{
    private static readonly TimeSpan QuietWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumWindow = TimeSpan.FromSeconds(10);
    private readonly object gate = new();
    private readonly Func<CancellationToken, Task<GoalLedgerProjection?>> observe;
    private readonly Action<Exception> onError;
    private readonly TimeProvider time;
    private readonly CancellationTokenSource lifetime;
    private readonly Channel<byte> wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly ITimer timer;
    private readonly Task worker;
    private GoalLedgerProjection? latestProjection;
    private long projectionGeneration;
    private bool projectionInvalidated;
    private bool pending;
    private bool composing;
    private long firstRequest;
    private long lastRequest;
    private int disposed;

    internal GoalLedgerRefreshSession(
        Func<CancellationToken, Task<GoalLedgerProjection?>> observe,
        GoalLedgerProjection? initialProjection,
        CancellationToken lifetime,
        Action<Exception> onError,
        TimeProvider? timeProvider = null)
    {
        this.observe = observe;
        this.onError = onError;
        time = timeProvider ?? TimeProvider.System;
        this.lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        latestProjection = initialProjection;
        timer = time.CreateTimer(_ => wake.Writer.TryWrite(0), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        worker = RunAsync();
    }

    internal GoalLedgerProjection? LatestProjection
    {
        get { lock (gate) return latestProjection; }
    }

    internal bool ProjectionInvalidated
    {
        get { lock (gate) return projectionInvalidated; }
    }

    internal long ProjectionGeneration
    {
        get { lock (gate) return projectionGeneration; }
    }

    internal void InvalidateProjection()
    {
        lock (gate)
        {
            if (disposed != 0 || lifetime.IsCancellationRequested) return;
            projectionGeneration = checked(projectionGeneration + 1);
            latestProjection = null;
            projectionInvalidated = true;
        }
        Request();
    }

    internal void Request()
    {
        lock (gate)
        {
            if (disposed != 0 || lifetime.IsCancellationRequested) return;
            lastRequest = time.GetTimestamp();
            if (!pending) firstRequest = lastRequest;
            pending = true;
            ArmTimer();
        }
    }

    internal void SetToolComposition(bool value)
    {
        lock (gate)
        {
            if (disposed != 0 || lifetime.IsCancellationRequested || composing == value) return;
            composing = value;
            // Composition is not evidence and may legitimately outlast the maximum
            // window. Start a fresh quiet window when that suspension ends.
            if (!value && pending) firstRequest = lastRequest = time.GetTimestamp();
            ArmTimer();
        }
    }

    private TimeSpan RemainingWindow()
    {
        var now = time.GetTimestamp();
        var quiet = QuietWindow - time.GetElapsedTime(lastRequest, now);
        var maximum = MaximumWindow - time.GetElapsedTime(firstRequest, now);
        return quiet < maximum ? quiet : maximum;
    }

    private void ArmTimer()
    {
        if (!pending || composing)
        {
            timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        var remaining = RemainingWindow();
        timer.Change(remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining, Timeout.InfiniteTimeSpan);
    }

    private async Task RunAsync()
    {
        try
        {
            while (await wake.Reader.WaitToReadAsync(lifetime.Token))
            {
                wake.Reader.TryRead(out _);
                long observedGeneration;
                lock (gate)
                {
                    if (disposed != 0) return;
                    if (!pending || composing) continue;
                    if (RemainingWindow() > TimeSpan.Zero)
                    {
                        ArmTimer();
                        continue;
                    }
                    pending = false;
                    observedGeneration = projectionGeneration;
                    timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                try
                {
                    var projection = await observe(lifetime.Token);
                    if (projection is not null)
                    {
                        lock (gate)
                        {
                            // A source edit may invalidate a snapshot while its
                            // observation is awaiting the provider or commit.
                            if (observedGeneration == projectionGeneration)
                            {
                                latestProjection = projection;
                                projectionInvalidated = false;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    // A later evidence notification can request another observation;
                    // failure itself never schedules a retry or discards the prior ledger.
                    onError(exception);
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        bool ownsCleanup;
        lock (gate)
        {
            ownsCleanup = disposed == 0;
            disposed = 1;
        }
        if (!ownsCleanup)
        {
            await worker;
            return;
        }
        try
        {
            await lifetime.CancelAsync();
            await timer.DisposeAsync();
            await worker;
        }
        finally
        {
            lifetime.Dispose();
        }
    }
}
