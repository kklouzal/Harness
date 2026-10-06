using Xunit;

namespace Harness.Server.Tests;

public sealed class OwnedTaskSettlementTests
{
    [Fact]
    public async Task CancellationFailureDoesNotSkipAnyClaimedSendOrHidePrimaryFailure()
    {
        using var lifetime = new CancellationTokenSource();
        var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new InvalidOperationException("owned operation failure");
        var callbackFailure = new IOException("owned callback failure");
        var sendFailure = new HttpRequestException("owned send failure");
        using var registration = lifetime.Token.Register(() =>
        {
            cancellationEntered.TrySetResult();
            throw callbackFailure;
        });
        var first = WaitAndFailAsync(releaseFirst.Task, sendFailure);
        var second = releaseSecond.Task;
        var cleanup = OwnedTaskSettlement.CancelAndJoinAsync(lifetime, [first, second], primary);
        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(cleanup.IsCompleted);
        releaseFirst.TrySetResult();
        await Assert.ThrowsAsync<HttpRequestException>(() => first);
        Assert.False(cleanup.IsCompleted);
        releaseSecond.TrySetResult();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => cleanup.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(primary, failure.InnerExceptions[0]);
        var complete = failure.Flatten().InnerExceptions;
        Assert.Contains(primary, complete);
        Assert.Contains(callbackFailure, complete);
        Assert.Contains(sendFailure, complete);
        Assert.True(first.IsCompleted);
        Assert.True(second.IsCompleted);
    }

    [Fact]
    public async Task SuccessfulCleanupPreservesExactPrimaryExceptionIdentity()
    {
        using var lifetime = new CancellationTokenSource();
        var primary = new IOException("owned operation failure");
        Assert.Same(primary, await Assert.ThrowsAsync<IOException>(() =>
            OwnedTaskSettlement.CancelAndJoinAsync(lifetime, [Task.CompletedTask], primary)));
        Assert.True(lifetime.IsCancellationRequested);
    }

    [Fact]
    public async Task SynchronousCancellationFailureStillJoinsOutstandingSend()
    {
        using var lifetime = new CancellationTokenSource();
        lifetime.Dispose();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = OwnedTaskSettlement.CancelAndJoinAsync(lifetime, [released.Task]);
        Assert.False(cleanup.IsCompleted);
        released.TrySetResult();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cleanup.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(released.Task.IsCompleted);
    }

    [Fact]
    public async Task CancelledSendIsObservedAfterEveryOtherSendHasJoined()
    {
        using var lifetime = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = Task.FromCanceled(new CancellationToken(true));
        var cleanup = OwnedTaskSettlement.CancelAndJoinAsync(lifetime, [cancelled, release.Task]);
        Assert.False(cleanup.IsCompleted);
        release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cleanup.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(release.Task.IsCompletedSuccessfully);
    }

    private static async Task WaitAndFailAsync(Task release, Exception failure)
    {
        await release;
        throw failure;
    }

    [Fact]
    public async Task SamePrimaryInJoinedWorkerIsRetainedOnceWithItsExactIdentity()
    {
        using var lifetime = new CancellationTokenSource();
        var primary = new IOException("Owned worker failure");
        var failure = await Assert.ThrowsAsync<IOException>(() => OwnedTaskSettlement.CancelAndJoinAsync(
            lifetime, [Task.FromException(primary)], primary));
        Assert.Same(primary, failure);
    }

    [Fact]
    public async Task EveryDistinctWorkerFailureIsPreservedNotOnlyTheAwaiterSelection()
    {
        using var lifetime = new CancellationTokenSource();
        var first = new IOException("Owned first failure");
        var second = new InvalidOperationException("Owned second failure");
        var failure = await Assert.ThrowsAsync<AggregateException>(() => OwnedTaskSettlement.CancelAndJoinAsync(
            lifetime, [Task.FromException(first), Task.FromException(second)]));
        Assert.Equal(2, failure.InnerExceptions.Count);
        Assert.Contains(first, failure.InnerExceptions);
        Assert.Contains(second, failure.InnerExceptions);
    }
}
