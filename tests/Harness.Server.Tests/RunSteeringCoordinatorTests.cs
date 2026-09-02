using Xunit;

namespace Harness.Server.Tests;

public sealed class RunSteeringCoordinatorTests
{
    [Fact]
    public async Task SteeringInputsRemainOrderedAndCompletionClosesTheRunLane()
    {
        var coordinator = new RunSteeringCoordinator();
        var runId = Guid.NewGuid();
        var firstDelivery = coordinator.TrySteerAsync(runId, "request-1", "first");
        var duplicateDelivery = coordinator.TrySteerAsync(
            runId, "request-1", "first");
        var latestDelivery = coordinator.TrySteerAsync(runId, "request-2", "latest");
        using var registration = coordinator.Register(runId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var reader = registration.ReadAllAsync(timeout.Token).GetAsyncEnumerator();

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("first", reader.Current.Content);
        reader.Current.Accept();
        Assert.True(await firstDelivery);
        Assert.True(await duplicateDelivery);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("latest", reader.Current.Content);
        reader.Current.Accept();
        Assert.True(await latestDelivery);
        coordinator.Complete(runId);
        Assert.False(await reader.MoveNextAsync());
        Assert.Equal(0, coordinator.EntryCount);
        Assert.False(await coordinator.TrySteerAsync(
            runId, "request-late", "too late"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.SteerAsync(runId, "request-late", "too late"));
    }

    [Fact]
    public void ARunCannotHaveTwoSteeringConsumers()
    {
        var coordinator = new RunSteeringCoordinator();
        var runId = Guid.NewGuid();
        using var registration = coordinator.Register(runId);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            coordinator.Register(runId));

        Assert.Contains("more than one consumer", exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompletionClosesAnInstructionAlreadyHeldByTheProvider()
    {
        var coordinator = new RunSteeringCoordinator();
        var runId = Guid.NewGuid();
        using var registration = coordinator.Register(runId);
        var delivery = coordinator.TrySteerAsync(runId, "held", "replacement");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var reader = registration.ReadAllAsync(timeout.Token)
            .GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());

        coordinator.Complete(runId);

        Assert.False(await delivery);
        Assert.False(await reader.MoveNextAsync());
    }
}
