using Xunit;

namespace Harness.Server.Tests;

public sealed class RunSteeringSourceReplacementTests
{
    [Fact]
    public async Task DelayedOldOfferCannotFollowAcknowledgedNewerAbaReplacement()
    {
        var coordinator = new RunSteeringCoordinator();
        var run = Guid.NewGuid();
        var source = Guid.NewGuid();
        using var lane = coordinator.Register(run);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = lane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        var preflightPassed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = Task.Run(async () =>
        {
            preflightPassed.SetResult();
            await releaseOld.Task;
            return await coordinator.TrySteerSourceReplacementAsync(run, "B1", "B", source, 1, deadline.Token);
        }, deadline.Token);
        await preflightPassed.Task;
        var c = coordinator.TrySteerSourceReplacementAsync(run, "C", "C", source, 2, deadline.Token);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("C", reader.Current.Content);
        reader.Current.Accept();
        Assert.True(await c);
        var latest = coordinator.TrySteerSourceReplacementAsync(run, "B2", "B", source, 3, deadline.Token);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("B", reader.Current.Content);
        reader.Current.Accept();
        Assert.True(await latest);
        releaseOld.SetResult();
        Assert.False(await old);
        Assert.False(lane.HasPendingInput);
        coordinator.Complete(run);
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public async Task EqualRevisionReplayKeepsOneInstructionAndRejectsChangedIdentityOrSource()
    {
        var coordinator = new RunSteeringCoordinator();
        var run = Guid.NewGuid();
        var source = Guid.NewGuid();
        using var lane = coordinator.Register(run);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = lane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        var first = coordinator.TrySteerSourceReplacementAsync(run, "same", "value", source, 0, deadline.Token);
        var replay = coordinator.TrySteerSourceReplacementAsync(run, "same", "value", source, 0, deadline.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.TrySteerSourceReplacementAsync(
            run, "different-id", "value", source, 0, deadline.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.TrySteerSourceReplacementAsync(
            run, "same", "changed", source, 0, deadline.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.TrySteerSourceReplacementAsync(
            run, "another-source", "value", Guid.NewGuid(), 1, deadline.Token));
        Assert.True(await reader.MoveNextAsync());
        reader.Current.Accept();
        Assert.True(await first);
        Assert.True(await replay);
        Assert.True(await coordinator.TrySteerSourceReplacementAsync(run, "same", "value", source, 0, deadline.Token));
        coordinator.Complete(run);
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public async Task ReplacementsDoNotCollapseOrderedAdditiveFollowupsAndRunsAreIsolated()
    {
        var coordinator = new RunSteeringCoordinator();
        var run = Guid.NewGuid();
        var other = Guid.NewGuid();
        var source = Guid.NewGuid();
        using var lane = coordinator.Register(run);
        using var otherLane = coordinator.Register(other);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = lane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        await using var otherReader = otherLane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Task<bool>[] deliveries = [
            coordinator.TrySteerAsync(run, "additive-1", "followup one", deadline.Token),
            coordinator.TrySteerSourceReplacementAsync(run, "replace", "replacement", source, 9, deadline.Token),
            coordinator.TrySteerAsync(run, "additive-2", "followup two", deadline.Token)];
        foreach (var expected in new[] { "followup one", "replacement", "followup two" })
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(expected, reader.Current.Content);
            reader.Current.Accept();
        }
        Assert.All(await Task.WhenAll(deliveries), value => Assert.True(value));
        var separate = coordinator.TrySteerSourceReplacementAsync(other, "replace", "independent", Guid.NewGuid(), 0, deadline.Token);
        Assert.True(await otherReader.MoveNextAsync());
        otherReader.Current.Accept();
        Assert.True(await separate);
        coordinator.Complete(run);
        coordinator.Complete(other);
    }

    [Fact]
    public async Task PendingReplacementRetainsBudgetUntilPhysicalDeliverySettles()
    {
        var coordinator = new RunSteeringCoordinator();
        var run = Guid.NewGuid();
        var source = Guid.NewGuid();
        var wholeBudget = new string('x', HarnessProviderLimits.MaxAggregateContextContentBytes);
        using var lane = coordinator.Register(run);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = lane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        var first = coordinator.TrySteerSourceReplacementAsync(run, "first", wholeBudget, source, 1, deadline.Token);
        Assert.True(await reader.MoveNextAsync());
        Assert.False(await coordinator.TrySteerSourceReplacementAsync(run, "second", "y", source, 2, deadline.Token));
        // Capacity refusal must not retire the latest replay identity.
        var replay = coordinator.TrySteerSourceReplacementAsync(run, "first", wholeBudget, source, 1, deadline.Token);
        reader.Current.Accept();
        Assert.True(await first);
        Assert.True(await replay);
        var second = coordinator.TrySteerSourceReplacementAsync(run, "second", wholeBudget, source, 2, deadline.Token);
        Assert.True(await reader.MoveNextAsync());
        reader.Current.Accept();
        Assert.True(await second);
        Assert.False(await coordinator.TrySteerSourceReplacementAsync(run, "first", wholeBudget, source, 1, deadline.Token));
        coordinator.Complete(run);
    }

    [Fact]
    public async Task Utf8ByteBudgetIncludesAcceptedAdditiveReplayAndRejectsWithoutEnqueue()
    {
        var coordinator = new RunSteeringCoordinator();
        var run = Guid.NewGuid();
        using var lane = coordinator.Register(run);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = lane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        var text = new string('é', HarnessProviderLimits.MaxAggregateContextContentBytes / 2);
        var accepted = coordinator.TrySteerAsync(run, "full", text, deadline.Token);
        Assert.True(await reader.MoveNextAsync());
        reader.Current.Accept();
        Assert.True(await accepted);
        Assert.True(await coordinator.TrySteerAsync(run, "full", text, deadline.Token));
        Assert.False(await coordinator.TrySteerAsync(run, "overflow", "x", deadline.Token));
        coordinator.Complete(run);
        Assert.False(await reader.MoveNextAsync());
        Assert.False(await coordinator.TrySteerAsync(Guid.NewGuid(), "oversized",
            new string('x', HarnessProviderLimits.MaxAggregateContextContentBytes + 1), deadline.Token));
        Assert.Equal(0, coordinator.EntryCount);
    }

    [Fact]
    public async Task CancelledWaitDoesNotReleaseAdmittedInputBeforeDeliveryAndPreCancelledDoesNotOffer()
    {
        var coordinator = new RunSteeringCoordinator();
        var run = Guid.NewGuid();
        var source = Guid.NewGuid();
        using var lane = coordinator.Register(run);
        using var waiting = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = lane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        var text = new string('x', HarnessProviderLimits.MaxAggregateContextContentBytes);
        var first = coordinator.TrySteerSourceReplacementAsync(run, "first", text, source, 1, waiting.Token);
        Assert.True(await reader.MoveNextAsync());
        waiting.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(lane.HasPendingInput);
        Assert.False(await coordinator.TrySteerSourceReplacementAsync(run, "second", "y", source, 2, deadline.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.TrySteerAsync(
            Guid.NewGuid(), "already-cancelled", "must not enqueue", waiting.Token));
        Assert.Equal(1, coordinator.EntryCount);
        reader.Current.Accept();
        Assert.True(await coordinator.TrySteerSourceReplacementAsync(run, "first", text, source, 1, deadline.Token));
        var next = coordinator.TrySteerSourceReplacementAsync(run, "second", "y", source, 2, deadline.Token);
        Assert.True(await reader.MoveNextAsync());
        reader.Current.Accept();
        Assert.True(await next);
        coordinator.Complete(run);
    }
}
