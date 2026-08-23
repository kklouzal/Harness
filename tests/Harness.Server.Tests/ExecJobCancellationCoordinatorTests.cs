using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecJobCancellationCoordinatorTests
{
    [Fact]
    public void CancelBeforeRegisterIsObservedImmediately()
    {
        using var coordinator = new ExecJobCancellationCoordinator();
        var id = Guid.NewGuid();

        coordinator.Cancel(id);
        using var registration = coordinator.Register(id, CancellationToken.None);

        Assert.True(registration.IsCancellationRequested);
        coordinator.Complete(id);
    }

    [Fact]
    public void RegisterBeforeCancelIsCancelledAndCompleteAllowsFreshRegistration()
    {
        using var coordinator = new ExecJobCancellationCoordinator();
        var id = Guid.NewGuid();
        using var registration = coordinator.Register(id, CancellationToken.None);

        coordinator.Cancel(id);

        Assert.True(registration.IsCancellationRequested);
        coordinator.Complete(id);
        using var nextRegistration = coordinator.Register(id, CancellationToken.None);
        Assert.False(nextRegistration.IsCancellationRequested);
    }
}
