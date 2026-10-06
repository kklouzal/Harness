using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecJobWakeSignalTests
{
    [Fact]
    public async Task StartOnlyWakesStartedWaitersAndTerminalWakesBothKinds()
    {
        using var signal = new ExecJobWakeSignal();
        var job = Guid.NewGuid();
        using var started = signal.RegisterStarted(job);
        using var terminal = signal.RegisterCompletion(job);
        signal.SignalStarted(job);
        await started.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(terminal.Completion.IsCompleted);
        using var awaitingStart = signal.RegisterStarted(job);
        signal.SignalCompleted(job);
        await Task.WhenAll(terminal.Completion, awaitingStart.Completion).WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DisposedStartWaitDoesNotRemoveReplacementRegistration()
    {
        using var signal = new ExecJobWakeSignal();
        var job = Guid.NewGuid();
        var old = signal.RegisterStarted(job);
        signal.SignalStarted(job);
        using var replacement = signal.RegisterStarted(job);
        old.Dispose();
        signal.SignalStarted(job);
        await replacement.Completion.WaitAsync(TimeSpan.FromSeconds(1));
    }
    [Fact]
    public async Task CompletionSignalReleasesEveryWaiterForOnlyThatJob()
    {
        using var signal = new ExecJobWakeSignal();
        var completedJob = Guid.NewGuid();
        var otherJob = Guid.NewGuid();
        using var first = signal.RegisterCompletion(completedJob);
        using var second = signal.RegisterCompletion(completedJob);
        using var other = signal.RegisterCompletion(otherJob);

        signal.SignalCompleted(completedJob);

        await Task.WhenAll(first.Completion, second.Completion).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(other.Completion.IsCompleted);
        signal.SignalCompleted(otherJob);
        await other.Completion.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DisposingOneRegistrationDoesNotRemoveAnotherWaiter()
    {
        using var signal = new ExecJobWakeSignal();
        var jobId = Guid.NewGuid();
        var removed = signal.RegisterCompletion(jobId);
        using var remaining = signal.RegisterCompletion(jobId);

        removed.Dispose();
        signal.SignalCompleted(jobId);

        Assert.False(removed.Completion.IsCompleted);
        await remaining.Completion.WaitAsync(TimeSpan.FromSeconds(1));
    }
}
