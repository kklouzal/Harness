using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CleanupDiagnosticTests
{
    [Fact]
    public async Task SuccessRunsTheSuppliedDiagnosticOnce()
    {
        var count = 0;
        Assert.True(await CleanupDiagnostic.TryPersistAsync(_ => { count++; return Task.CompletedTask; },
            Guid.NewGuid(), NullLogger.Instance, CancellationToken.None));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task TransientStorageTimeoutDoesNotEscapeCleanupHandler()
    {
        Assert.False(await CleanupDiagnostic.TryPersistAsync(_ => throw new NpgsqlException("timeout", new TimeoutException()),
            Guid.NewGuid(), NullLogger.Instance, CancellationToken.None));
        Assert.False(await CleanupDiagnostic.TryPersistAsync(_ => throw new TimeoutException(),
            Guid.NewGuid(), NullLogger.Instance, CancellationToken.None));
    }

    [Fact]
    public async Task SharedDeadlineCanExpireBetweenTheTwoDiagnosticWrites()
    {
        using var deadline = new CancellationTokenSource();
        Assert.True(await CleanupDiagnostic.TryPersistAsync(_ => { deadline.Cancel(); return Task.CompletedTask; },
            Guid.NewGuid(), NullLogger.Instance, deadline.Token));
        Assert.False(await CleanupDiagnostic.TryPersistAsync(token => { token.ThrowIfCancellationRequested(); return Task.CompletedTask; },
            Guid.NewGuid(), NullLogger.Instance, deadline.Token));
    }

    [Fact]
    public async Task UnrelatedCancellationAndPermanentFailuresAreNotHidden()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() => CleanupDiagnostic.TryPersistAsync(
            _ => throw new OperationCanceledException(), Guid.NewGuid(), NullLogger.Instance, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => CleanupDiagnostic.TryPersistAsync(
            _ => throw new ArgumentException("invalid configuration"), Guid.NewGuid(), NullLogger.Instance, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CleanupDiagnostic.TryPersistAsync(
            _ => throw new InvalidOperationException("bug"), Guid.NewGuid(), NullLogger.Instance, CancellationToken.None));
    }
}
