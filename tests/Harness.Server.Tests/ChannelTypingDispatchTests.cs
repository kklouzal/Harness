using System.Collections.Concurrent;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelTypingDispatchTests
{
    [Fact]
    public async Task HeldFirstFourBackpressureFifthWithoutDroppingAnyTarget()
    {
        var targets = Targets(6);
        var gates = targets.ToDictionary(target => target.Indicator.Id, _ => Signal());
        var entered = new ConcurrentQueue<Guid>();
        var firstFour = Signal(); var fifth = Signal();
        var count = 0; var running = 0; var peak = 0;
        async Task Update(ChannelTypingTarget target, bool typing, CancellationToken token)
        {
            Assert.True(typing);
            entered.Enqueue(target.Indicator.Id);
            var current = Interlocked.Increment(ref running);
            int seen;
            do { seen = Volatile.Read(ref peak); } while (current > seen && Interlocked.CompareExchange(ref peak, current, seen) != seen);
            var admitted = Interlocked.Increment(ref count);
            if (admitted == 4) firstFour.TrySetResult();
            if (admitted == 5) fifth.TrySetResult();
            try { await gates[target.Indicator.Id].Task; }
            finally { Interlocked.Decrement(ref running); }
        }
        var operation = ChannelTypingWorker.ApplyTransitionsAsync([], targets, Update, CancellationToken.None);
        try
        {
            await firstFour.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(targets.Take(4).Select(target => target.Indicator.Id), entered);
            Assert.False(fifth.Task.IsCompleted);
            Assert.False(operation.IsCompleted);
            gates[targets[0].Indicator.Id].TrySetResult();
            await fifth.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(targets.Take(5).Select(target => target.Indicator.Id), entered);
        }
        finally
        {
            foreach (var gate in gates.Values) gate.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(targets.Select(target => target.Indicator.Id), entered);
        Assert.Equal(4, peak);
        Assert.Equal(0, running);
    }

    [Fact]
    public async Task EveryStoppedTargetPhysicallyCompletesBeforeAnyActiveStart()
    {
        var stopped = Targets(6); var active = Targets(3);
        var hold = Signal(); var firstFour = Signal();
        var stopsEntered = 0; var stopsFinished = 0; var startsEntered = 0;
        async Task Update(ChannelTypingTarget target, bool typing, CancellationToken token)
        {
            if (typing)
            {
                Assert.Equal(stopped.Length, Volatile.Read(ref stopsFinished));
                Interlocked.Increment(ref startsEntered);
            }
            else
            {
                if (Interlocked.Increment(ref stopsEntered) == 4) firstFour.TrySetResult();
                await hold.Task;
                Interlocked.Increment(ref stopsFinished);
            }
        }
        var operation = ChannelTypingWorker.ApplyTransitionsAsync(stopped, active, Update, CancellationToken.None);
        try
        {
            await firstFour.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, Volatile.Read(ref startsEntered));
            Assert.False(operation.IsCompleted);
        }
        finally { hold.TrySetResult(); await operation.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.Equal(stopped.Length, stopsEntered);
        Assert.Equal(active.Length, startsEntered);
    }

    [Fact]
    public async Task CallerCancellationJoinsHeldUpdatesAndDoesNotAdmitTheFifth()
    {
        using var caller = new CancellationTokenSource();
        var hold = Signal(); var firstFour = Signal(); var entered = 0; var finished = 0;
        async Task Update(ChannelTypingTarget target, bool typing, CancellationToken token)
        {
            if (Interlocked.Increment(ref entered) == 4) firstFour.TrySetResult();
            await hold.Task;
            Assert.True(token.IsCancellationRequested);
            Interlocked.Increment(ref finished);
        }
        var operation = ChannelTypingWorker.ApplyTransitionsAsync([], Targets(8), Update, caller.Token);
        await firstFour.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        Assert.False(operation.IsCompleted);
        hold.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(4, entered);
        Assert.Equal(4, finished);
    }

    [Fact]
    public async Task SynchronousAdmissionAndCancellationCallbackFailuresStillJoinEarlierUpdates()
    {
        var hold = Signal(); var cancelling = Signal();
        var primary = new IOException("Synchronous fourth update failed");
        var callbackFailure = new InvalidOperationException("Owned callback failed");
        var workerFailure = new IOException("Held update failed during settlement");
        var entered = 0; var completed = 0;
        Task Update(ChannelTypingTarget target, bool typing, CancellationToken token)
        {
            if (++entered == 4) throw primary;
            return HeldAsync();
            async Task HeldAsync()
            {
                using var registration = token.Register(() =>
                {
                    cancelling.TrySetResult();
                    throw callbackFailure;
                });
                try { await hold.Task; throw workerFailure; }
                finally { Interlocked.Increment(ref completed); }
            }
        }
        var operation = ChannelTypingWorker.ApplyTransitionsAsync([], Targets(7), Update, CancellationToken.None);
        await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(operation.IsCompleted);
        hold.TrySetResult();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        var failures = failure.Flatten().InnerExceptions;
        Assert.Contains(primary, failures);
        Assert.Contains(callbackFailure, failures);
        Assert.Contains(workerFailure, failures);
        Assert.Same(primary, failure.InnerExceptions[0]);
        Assert.Equal(4, entered);
        Assert.Equal(3, completed);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ChannelTypingTarget[] Targets(int count) => Enumerable.Range(0, count)
        .Select(index => new ChannelTypingTarget(new(Guid.NewGuid(), Guid.NewGuid(), "fixture", JsonSerializer.SerializeToElement(new { })),
            new(Guid.NewGuid(), "group", new("scope", "conversation-" + index, null), null)))
        .ToArray();
}
