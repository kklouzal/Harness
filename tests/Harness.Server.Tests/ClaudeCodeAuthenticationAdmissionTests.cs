using Xunit;

namespace Harness.Server.Tests;

public sealed class ClaudeCodeAuthenticationAdmissionTests
{
    [Fact]
    public async Task All64NativeReadersCanRemainActiveTogether()
    {
        var admission = new ClaudeCodeAccountAdmission();
        var readers = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => admission.AcquireSharedAsync(CancellationToken.None)));
        using var blocked = new CancellationTokenSource();
        var extra = admission.AcquireSharedAsync(blocked.Token);
        Assert.False(extra.IsCompleted);
        blocked.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extra);
        foreach (var reader in readers) reader.Dispose();
        using var writer = await admission.AcquireExclusiveAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PendingWriterBlocksNewReadersAndWaitsForEveryPriorReader()
    {
        var admission = new ClaudeCodeAccountAdmission();
        var first = await admission.AcquireSharedAsync(CancellationToken.None);
        var second = await admission.AcquireSharedAsync(CancellationToken.None);
        var pending = admission.AcquireExclusiveAsync(CancellationToken.None);
        var after = admission.AcquireSharedAsync(CancellationToken.None);
        Assert.False(pending.IsCompleted);
        Assert.False(after.IsCompleted);
        first.Dispose();
        Assert.False(pending.IsCompleted);
        second.Dispose();
        var writer = await pending;
        Assert.False(after.IsCompleted);
        writer.Dispose();
        using var admitted = await after;
    }

    [Fact]
    public async Task CancellationRollsBackOnlyTheWritersActuallyAcquiredPermits()
    {
        var admission = new ClaudeCodeAccountAdmission();
        using var first = await admission.AcquireSharedAsync(CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        var pending = admission.AcquireExclusiveAsync(cancelled.Token);
        Assert.False(pending.IsCompleted);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var rest = await Task.WhenAll(Enumerable.Range(0, 63).Select(_ => admission.AcquireSharedAsync(CancellationToken.None)));
        foreach (var reader in rest) reader.Dispose();
        first.Dispose();
        using var writer = await admission.AcquireExclusiveAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LeaseDoubleDisposalCannotManufactureExtraReaderPermits()
    {
        var admission = new ClaudeCodeAccountAdmission();
        var writer = await admission.AcquireExclusiveAsync(CancellationToken.None);
        writer.Dispose();
        writer.Dispose();
        var readers = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => admission.AcquireSharedAsync(CancellationToken.None)));
        foreach (var reader in readers) { reader.Dispose(); reader.Dispose(); }
        using var next = await admission.AcquireExclusiveAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupQuarantineBlocksBothReadersAndWritersBeforePermitsAreReleased(bool writer)
    {
        var admission = new ClaudeCodeAccountAdmission();
        var owned = writer ? await admission.AcquireExclusiveAsync(CancellationToken.None)
            : await admission.AcquireSharedAsync(CancellationToken.None);
        admission.Quarantine();
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => admission.AcquireSharedAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => admission.AcquireExclusiveAsync(CancellationToken.None));
        owned.Dispose();
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => admission.AcquireSharedAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => admission.AcquireExclusiveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task QuarantineWhileWriterWaitsRollsBackItsPartialAdmission()
    {
        var admission = new ClaudeCodeAccountAdmission();
        var reader = await admission.AcquireSharedAsync(CancellationToken.None);
        var pending = admission.AcquireExclusiveAsync(CancellationToken.None);
        var after = admission.AcquireSharedAsync(CancellationToken.None);
        admission.Quarantine();
        reader.Dispose();
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => pending);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => after);
    }

    [Fact]
    public async Task CancellationAtTurnstileDoesNotReleaseAnotherWritersLease()
    {
        var admission = new ClaudeCodeAccountAdmission();
        var writer = await admission.AcquireExclusiveAsync(CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        var waitingWriter = admission.AcquireExclusiveAsync(cancelled.Token);
        var waitingReader = admission.AcquireSharedAsync(cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingWriter);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingReader);
        var after = admission.AcquireSharedAsync(CancellationToken.None);
        Assert.False(after.IsCompleted);
        writer.Dispose();
        using var reader = await after;
    }

    [Fact]
    public async Task ManagedLoginGenerationChangesOnlyThroughExplicitSuccessPublication()
    {
        var admission = new ClaudeCodeAccountAdmission();
        Assert.Equal(0, admission.Generation);
        using (await admission.AcquireSharedAsync(CancellationToken.None)) Assert.Equal(0, admission.Generation);
        using (await admission.AcquireExclusiveAsync(CancellationToken.None))
        {
            admission.BeginManagedLogin();
            admission.CompleteManagedLogin();
            Assert.Equal(1, admission.Generation);
        }
        using (await admission.AcquireExclusiveAsync(CancellationToken.None)) Assert.Equal(1, admission.Generation);
    }

    [Fact]
    public async Task PossibleCredentialPublicationKeepsScopeUnavailableUntilVerifiedSuccess()
    {
        var admission = new ClaudeCodeAccountAdmission();
        Assert.Equal(0, admission.RequireAvailableGeneration());
        using (await admission.AcquireExclusiveAsync(CancellationToken.None))
        {
            admission.BeginManagedLogin();
            Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
            admission.LeaveManagedLoginUnresolved();
        }
        using (await admission.AcquireSharedAsync(CancellationToken.None))
            Assert.Throws<ProviderUnavailableException>(() => admission.RequireAvailableGeneration());
        Assert.Equal(0, admission.Generation);
        using (await admission.AcquireExclusiveAsync(CancellationToken.None))
        {
            admission.BeginManagedLogin();
            admission.CompleteManagedLogin();
        }
        Assert.Equal(1, admission.RequireAvailableGeneration());
    }

    [Fact]
    public void SuccessWithoutAnOwnedPendingScopeIsAnInvariantFailure()
    {
        var admission = new ClaudeCodeAccountAdmission();
        Assert.Throws<ProviderProtocolException>(() => admission.CompleteManagedLogin());
        Assert.Equal(0, admission.Generation);
    }
}
