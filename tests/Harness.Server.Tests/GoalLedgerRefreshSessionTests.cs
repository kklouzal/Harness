using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerRefreshSessionTests
{
    [Fact]
    public async Task QuickFireEvidenceCoalescesAndIdleDoesNotPoll()
    {
        var time = new ManualTimeProvider();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var session = new GoalLedgerRefreshSession(_ =>
        {
            Interlocked.Increment(ref calls);
            observed.TrySetResult();
            return Task.FromResult<GoalLedgerProjection?>(new("ledger", 2));
        }, new("original", 1), TestContext.Current.CancellationToken, exception => Assert.Fail(exception.ToString()), time);
        Assert.Null(time.Due);
        session.Request();
        time.Advance(TimeSpan.FromSeconds(1));
        for (var index = 0; index < 100; index++) session.Request();
        Assert.Equal(TimeSpan.FromSeconds(3), time.Due);
        Assert.Equal(0, calls);
        time.Advance(TimeSpan.FromSeconds(2));
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await session.DisposeAsync();
        Assert.Equal(1, calls);
        Assert.Equal(2, session.LatestProjection!.Revision);
        Assert.Null(time.Due);
    }

    [Fact]
    public async Task ContinuousEvidenceIsBoundedByMaximumWindow()
    {
        var time = new ManualTimeProvider();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new GoalLedgerRefreshSession(_ =>
        {
            observed.TrySetResult();
            return Task.FromResult<GoalLedgerProjection?>(null);
        }, null, TestContext.Current.CancellationToken, exception => Assert.Fail(exception.ToString()), time);
        session.Request();
        for (var second = 1; second < 10; second++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            session.Request();
        }
        Assert.Equal(TimeSpan.FromSeconds(10), time.Due);
        time.Advance(TimeSpan.FromSeconds(1));
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CompositionSuspendsBeyondMaximumAndThenAllowsQuietWindow()
    {
        var time = new ManualTimeProvider();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new GoalLedgerRefreshSession(_ =>
        {
            observed.TrySetResult();
            return Task.FromResult<GoalLedgerProjection?>(null);
        }, null, TestContext.Current.CancellationToken, exception => Assert.Fail(exception.ToString()), time);
        session.Request();
        session.SetToolComposition(true);
        time.Advance(TimeSpan.FromHours(1));
        session.Request();
        Assert.Null(time.Due);
        Assert.False(observed.Task.IsCompleted);
        session.SetToolComposition(false);
        Assert.Equal(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(2), time.Due);
        time.Advance(TimeSpan.FromSeconds(2));
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task InFlightRequestsKeepOnePendingObservationWithoutCancellation()
    {
        var time = new ManualTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var session = new GoalLedgerRefreshSession(async token =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            else second.TrySetResult();
            return new("ledger", calls);
        }, null, TestContext.Current.CancellationToken, exception => Assert.Fail(exception.ToString()), time);
        session.Request();
        time.Advance(TimeSpan.FromSeconds(2));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var index = 0; index < 100; index++) session.Request();
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, calls);
        release.TrySetResult();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await session.DisposeAsync();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FailurePreservesProjectionDoesNotRetryAndLaterRequestRecovers()
    {
        var time = new ManualTimeProvider();
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var expected = new InvalidOperationException("Observer failed");
        await using var session = new GoalLedgerRefreshSession(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw expected;
            recovered.TrySetResult();
            return Task.FromResult<GoalLedgerProjection?>(null);
        }, new("preserved", 7), TestContext.Current.CancellationToken,
            exception => failure.TrySetResult(exception), time);
        session.Request();
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Same(expected, await failure.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(time.Due);
        Assert.Equal(7, session.LatestProjection!.Revision);
        session.Request();
        time.Advance(TimeSpan.FromSeconds(2));
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await session.DisposeAsync();
        Assert.Equal(7, session.LatestProjection!.Revision);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SourceInvalidationRejectsInFlightProjectionAndPublishesFreshReplacement()
    {
        var time = new ManualTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var session = new GoalLedgerRefreshSession(async token =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return new("stale", 2);
            }
            freshStarted.TrySetResult();
            await releaseFresh.Task;
            return new("fresh", 3);
        }, new("original", 1), TestContext.Current.CancellationToken,
            exception => Assert.Fail(exception.ToString()), time);
        session.Request();
        time.Advance(TimeSpan.FromSeconds(2));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        session.InvalidateProjection();
        Assert.Null(session.LatestProjection);
        Assert.True(session.ProjectionInvalidated);
        time.Advance(TimeSpan.FromSeconds(2));
        release.TrySetResult();
        await freshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Starting the second call proves the first result has been processed.
        Assert.Null(session.LatestProjection);
        Assert.True(session.ProjectionInvalidated);
        releaseFresh.TrySetResult();
        await session.DisposeAsync();
        Assert.Equal(3, session.LatestProjection!.Revision);
        Assert.False(session.ProjectionInvalidated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRegenerationDoesNotRestoreInvalidatedProjection(bool throws)
    {
        var time = new ManualTimeProvider();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new GoalLedgerRefreshSession(_ =>
        {
            if (throws) throw new InvalidOperationException("Regeneration failed");
            completed.TrySetResult();
            return Task.FromResult<GoalLedgerProjection?>(null);
        }, new("invalid", 1), TestContext.Current.CancellationToken,
            _ => completed.TrySetResult(), time);
        session.InvalidateProjection();
        time.Advance(TimeSpan.FromSeconds(2));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await session.DisposeAsync();
        Assert.Null(session.LatestProjection);
        Assert.True(session.ProjectionInvalidated);
    }

    [Fact]
    public async Task DisposeCancelsAndJoinsOwnedObservation()
    {
        var time = new ManualTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new GoalLedgerRefreshSession(async token =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally
            {
                cancelled.TrySetResult();
                await releaseCleanup.Task;
            }
            return null;
        }, null, TestContext.Current.CancellationToken, exception => Assert.Fail(exception.ToString()), time);
        session.Request();
        time.Advance(TimeSpan.FromSeconds(2));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var disposal = session.DisposeAsync().AsTask();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(disposal.IsCompleted);
        session.Request();
        session.SetToolComposition(true);
        releaseCleanup.TrySetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(time.Due);
    }

    internal sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object gate = new();
        private long ticks;
        private ManualTimer? timer;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (gate) return ticks; }
        internal TimeSpan? Due { get { lock (gate) return timer?.Due; } }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                timer = new ManualTimer(this, callback, state);
                timer.Change(dueTime, period);
                return timer;
            }
        }

        internal void Advance(TimeSpan duration)
        {
            ManualTimer? fire = null;
            lock (gate)
            {
                ticks += duration.Ticks;
                if (timer?.Due is { } due && due.Ticks <= ticks)
                {
                    fire = timer;
                    timer.Due = null;
                }
            }
            fire?.Fire();
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            internal TimeSpan? Due;
            private bool disposed;
            internal void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.gate)
                {
                    Assert.Equal(Timeout.InfiniteTimeSpan, period);
                    if (disposed) return false;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : TimeSpan.FromTicks(owner.ticks) + dueTime;
                    return true;
                }
            }
            public void Dispose() { lock (owner.gate) { disposed = true; Due = null; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
