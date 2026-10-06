using Xunit;

namespace Harness.Server.Tests;

public sealed class OwnedCancellationSignalTests
{
    [Fact]
    public void ParentLifetimeCancellationUsesTheSamePinnedRetirement()
    {
        using var lifetime = new CancellationTokenSource();
        using var signal = new OwnedCancellationSignal(lifetime.Token);
        var observed = false;
        using var first = signal.Token.Register(() => observed = true);
        using var second = signal.Token.Register(signal.Dispose);
        lifetime.Cancel();
        Assert.True(observed);
        Assert.Throws<ObjectDisposedException>(() => signal.Token);
    }

    [Fact]
    public void AlreadyCancelledParentIsObservedBeforeFirstRegistration()
    {
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel();
        using var signal = new OwnedCancellationSignal(lifetime.Token);
        Assert.True(signal.Token.IsCancellationRequested);
        var observed = false;
        using var callback = signal.Token.Register(() => observed = true);
        Assert.True(observed);
    }

    [Fact]
    public void RetirementInsideCallbackDoesNotSuppressRemainingCallbacks()
    {
        using var signal = new OwnedCancellationSignal();
        var observed = new List<int>();
        using var first = signal.Token.Register(() => observed.Add(1));
        using var second = signal.Token.Register(() =>
        {
            observed.Add(2);
            signal.Dispose();
        });
        signal.Cancel();
        Assert.Equal([2, 1], observed);
        signal.Cancel();
        signal.Dispose();
        Assert.Equal([2, 1], observed);
    }

    [Fact]
    public void CallbackFailureStillRetiresSignalAndRunsOtherCallbacks()
    {
        using var signal = new OwnedCancellationSignal();
        var observed = false;
        using var first = signal.Token.Register(() => observed = true);
        using var second = signal.Token.Register(() =>
        {
            signal.Dispose();
            throw new InvalidOperationException("callback failed");
        });
        var failure = Assert.Throws<AggregateException>(signal.Cancel);
        Assert.IsType<InvalidOperationException>(Assert.Single(failure.InnerExceptions));
        Assert.True(observed);
        signal.Cancel();
        Assert.Throws<ObjectDisposedException>(() => signal.Token);
    }

    [Fact]
    public async Task CancellationCallbacksCanUseRunCoordinatorFromAnotherThread()
    {
        using var coordinator = new RunCancellationCoordinator();
        var runId = Guid.NewGuid();
        using var registration = coordinator.Register(runId, CancellationToken.None);
        var callbackRead = Task.CompletedTask;
        var progressed = false;
        using var callback = registration.Token.Register(() =>
        {
            callbackRead = Task.Run(() => Assert.Equal(1, coordinator.EntryCount));
            progressed = callbackRead.Wait(TimeSpan.FromSeconds(5));
        });
        // A synchronous CTS callback must not run with the membership lock held.
        coordinator.Cancel(runId);
        Assert.True(progressed);
        await callbackRead;
    }

    [Fact]
    public async Task CancellationCallbacksCanCompleteExecRegistrationFromAnotherThread()
    {
        using var coordinator = new ExecJobCancellationCoordinator();
        var jobId = Guid.NewGuid();
        using var registration = coordinator.Register(jobId, CancellationToken.None);
        var callbackCompletion = Task.CompletedTask;
        var progressed = false;
        using var callback = registration.Token.Register(() =>
        {
            callbackCompletion = Task.Run(() => coordinator.Complete(jobId));
            progressed = callbackCompletion.Wait(TimeSpan.FromSeconds(5));
        });
        coordinator.Cancel(jobId);
        Assert.True(progressed);
        await callbackCompletion;
        using var next = coordinator.Register(jobId, CancellationToken.None);
        Assert.False(next.IsCancellationRequested);
        coordinator.Complete(jobId);
    }

    [Fact]
    public async Task ConcurrentCancelAndRetirementKeepInFlightCallbacksAlive()
    {
        for (var iteration = 0; iteration < 32; iteration++)
        {
            using var signal = new OwnedCancellationSignal();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = 0;
            using var first = signal.Token.Register(() => observed++);
            using var held = signal.Token.Register(() =>
            {
                entered.TrySetResult();
                release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            });
            var cancel = Task.Run(signal.Cancel);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Run(signal.Cancel).WaitAsync(TimeSpan.FromSeconds(5));
                signal.Dispose();
            }
            finally
            {
                release.TrySetResult();
                await cancel.WaitAsync(TimeSpan.FromSeconds(5));
            }
            Assert.Equal(1, observed);
            Assert.Throws<ObjectDisposedException>(() => signal.Token);
        }
    }
}
