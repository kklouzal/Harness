using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecJobWakeRegistrationRaceTests
{
    [Fact]
    public void DisposingAnAlreadySignalledRegistrationDoesNotRemoveLaterWaiters()
    {
        using var signal = new ExecJobWakeSignal();
        var job = Guid.NewGuid();
        var previous = signal.RegisterCompletion(job);
        signal.SignalCompleted(job);
        using var next = signal.RegisterCompletion(job);

        previous.Dispose();
        previous.Dispose();
        Assert.False(next.Completion.IsCompleted);
        signal.SignalCompleted(job);
        Assert.True(next.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public void NewWaiterCannotBeRemovedByLastOldWaiterDisposal()
    {
        using var signal = new ExecJobWakeSignal();
        var job = Guid.NewGuid();
        for (var iteration = 0; iteration < 10_000; iteration++)
        {
            var previous = signal.RegisterCompletion(job);
            ExecJobWakeSignal.CompletionRegistration? next = null;
            Parallel.Invoke(previous.Dispose, () => next = signal.RegisterCompletion(job));
            using var registration = next!;
            signal.SignalCompleted(job);
            Assert.True(registration.Completion.IsCompletedSuccessfully,
                "A registered waiter was detached by concurrent disposal.");
        }
    }
}
