using Xunit;

namespace Harness.Server.Tests;

public sealed class ServerRecoveryReadinessTests
{
    [Fact]
    public async Task RuntimeBarrierWaitsForBothRecoveryOwners()
    {
        var readiness = new ServerRecoveryReadiness();
        var wait = readiness.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);
        readiness.MarkRunsRecovered();
        Assert.False(wait.IsCompleted);
        readiness.MarkJobsRecovered();
        await wait;
        await readiness.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RuntimeBarrierPreservesFailureAndCancellation()
    {
        var readiness = new ServerRecoveryReadiness();
        var failure = new InvalidOperationException("Recovery failed before evidence was settled.");
        readiness.MarkFailed(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
            () => readiness.WaitAsync(TestContext.Current.CancellationToken)));
        using var cancellation = new CancellationTokenSource();
        var pending = new ServerRecoveryReadiness().WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }
}
