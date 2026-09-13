using Xunit;

namespace Harness.Server.Tests;

public sealed class LoginAdmissionBoundaryTests
{
    [Fact]
    public void SuccessfulReservationOwnsExactlyOneOfEachSlot()
    {
        using var active = new SemaphoreSlim(1, 1);
        using var retained = new SemaphoreSlim(3, 3);
        CodexAccountService.AcquireLoginSlots(active, retained, TestContext.Current.CancellationToken);
        Assert.Equal(0, active.CurrentCount);
        Assert.Equal(2, retained.CurrentCount);
    }

    [Fact]
    public void ActiveCapacityFailureDoesNotTakeARetainedSlot()
    {
        using var active = new SemaphoreSlim(0, 1);
        using var retained = new SemaphoreSlim(3, 3);
        Assert.Throws<CodexLoginCapacityException>(() =>
            CodexAccountService.AcquireLoginSlots(active, retained, TestContext.Current.CancellationToken));
        Assert.Equal(0, active.CurrentCount);
        Assert.Equal(3, retained.CurrentCount);
    }

    [Fact]
    public void RetainedCapacityFailureReturnsTheActiveSlotForTheNextAttempt()
    {
        using var active = new SemaphoreSlim(1, 1);
        using var retained = new SemaphoreSlim(0, 1);
        Assert.Throws<CodexLoginCapacityException>(() =>
            CodexAccountService.AcquireLoginSlots(active, retained, TestContext.Current.CancellationToken));
        Assert.Equal(1, active.CurrentCount);
        retained.Release();
        CodexAccountService.AcquireLoginSlots(active, retained, TestContext.Current.CancellationToken);
        Assert.Equal(0, active.CurrentCount);
        Assert.Equal(0, retained.CurrentCount);
    }

    [Fact]
    public void SecondReservationExceptionCannotPermanentlyConsumeTheOnlyActiveSlot()
    {
        using var active = new SemaphoreSlim(1, 1);
        var retained = new SemaphoreSlim(1, 1);
        retained.Dispose();
        // Deterministically exercise an exception thrown by the second Wait.
        // Mid-acquisition cancellation uses the same rollback boundary.
        Assert.Throws<ObjectDisposedException>(() =>
            CodexAccountService.AcquireLoginSlots(active, retained, TestContext.Current.CancellationToken));
        Assert.Equal(1, active.CurrentCount);
        using var replacement = new SemaphoreSlim(1, 1);
        CodexAccountService.AcquireLoginSlots(active, replacement, TestContext.Current.CancellationToken);
        Assert.Equal(0, active.CurrentCount);
    }

    [Fact]
    public void AlreadyCancelledAdmissionConsumesNeitherSlot()
    {
        using var active = new SemaphoreSlim(1, 1);
        using var retained = new SemaphoreSlim(1, 1);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            CodexAccountService.AcquireLoginSlots(active, retained, cancelled.Token));
        Assert.Equal(1, active.CurrentCount);
        Assert.Equal(1, retained.CurrentCount);
    }
}
