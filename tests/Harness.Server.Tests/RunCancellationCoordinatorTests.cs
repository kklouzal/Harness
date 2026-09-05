using Xunit;

public sealed class RunCancellationCoordinatorTests
{
    [Fact]
    public void CancelSignalsAlreadyRegisteredOperationAndCompletionRemovesEntry()
    {
        using var coordinator = new RunCancellationCoordinator();
        var runId = Guid.NewGuid();
        using (var registration = coordinator.Register(runId, CancellationToken.None))
        {
            coordinator.Cancel(runId);
            Assert.True(registration.Token.IsCancellationRequested);
            Assert.Equal(1, coordinator.EntryCount);
        }
        Assert.Equal(0, coordinator.EntryCount);
    }

    [Fact]
    public void UnregisteredAndLateCancellationDoNotRetainEntries()
    {
        using var coordinator = new RunCancellationCoordinator();
        var runId = Guid.NewGuid();
        coordinator.Cancel(runId);
        Assert.Equal(0, coordinator.EntryCount);
        using (var registration = coordinator.Register(runId, CancellationToken.None))
            Assert.False(registration.Token.IsCancellationRequested);
        coordinator.Cancel(runId);
        Assert.Equal(0, coordinator.EntryCount);
    }

    [Fact]
    public void DisposingOneOfMultipleRegistrationsKeepsCancellationActiveForTheOthers()
    {
        using var coordinator = new RunCancellationCoordinator();
        var runId = Guid.NewGuid();
        var first = coordinator.Register(runId, CancellationToken.None);
        var second = coordinator.Register(runId, CancellationToken.None);

        first.Dispose();
        coordinator.Cancel(runId);

        Assert.True(second.Token.IsCancellationRequested);
        Assert.Equal(1, coordinator.EntryCount);

        second.Dispose();
        Assert.Equal(0, coordinator.EntryCount);
    }

    [Fact]
    public void NormalCompletionAndShutdownAreIdempotentAndDoNotThrow()
    {
        var coordinator = new RunCancellationCoordinator();
        var registration = coordinator.Register(Guid.NewGuid(), CancellationToken.None);
        registration.Dispose();
        registration.Dispose();
        coordinator.Dispose();
        coordinator.Dispose();
        coordinator.Cancel(Guid.NewGuid());
        Assert.Equal(0, coordinator.EntryCount);
    }
}
