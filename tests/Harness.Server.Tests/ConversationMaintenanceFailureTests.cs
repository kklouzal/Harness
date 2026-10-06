using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationMaintenanceFailureTests
{
    [Fact]
    public void DiagnosticDoesNotExposeExceptionBodiesOrPrivateInputs()
    {
        const string privateBody = "secret arbitrary provider response and user prompt";
        Exception[] failures = [new ProviderContextDiagnosticException(privateBody),
            new ProviderProtocolException(privateBody), new InvalidOperationException(privateBody),
            new HttpRequestException(privateBody), new TimeoutException(privateBody)];
        foreach (var failure in failures)
        {
            var diagnostic = ConversationMaintenanceFailures.Diagnostic(failure);
            Assert.InRange(diagnostic.Length, 1, 1000);
            Assert.DoesNotContain(privateBody, diagnostic, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FailedDiagnosticRetainsPrimaryAndSecondaryFailures()
    {
        var primary = new ProviderContextDiagnosticException("original operation failed");
        var secondary = new InvalidOperationException("diagnostic storage failed");
        var failure = await Assert.ThrowsAsync<AggregateException>(() => ConversationMaintenanceFailures.PreserveFailureAsync(
            () => Task.FromException(secondary), primary, CancellationToken.None));
        Assert.Same(primary, failure.InnerExceptions[0]);
        Assert.Same(secondary, failure.InnerExceptions[1]);
    }

    [Fact]
    public async Task CancelledDiagnosticKeepsCancellationAndOriginalFailureContext()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var primary = new ProviderContextDiagnosticException("original operation failed");
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => ConversationMaintenanceFailures.PreserveFailureAsync(
            () => Task.FromCanceled(cancelled.Token), primary, cancelled.Token));
        Assert.Equal(cancelled.Token, failure.CancellationToken);
        Assert.Same(primary, Assert.IsType<AggregateException>(failure.InnerException).InnerExceptions[0]);
    }
}
