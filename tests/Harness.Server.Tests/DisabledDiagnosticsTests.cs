using Microsoft.Extensions.Logging;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DisabledDiagnosticsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalCleanupDiagnosticChecksEnablementBeforeLoggingButNeverSkipsPersistence(bool enabled)
    {
        var logger = new ProbeLogger(enabled);
        var failure = new TimeoutException("Controlled unavailable diagnostic storage");
        var run = Guid.NewGuid();
        var attempts = 0;
        var persisted = await CleanupDiagnostic.TryPersistAsync(_ =>
        {
            attempts++;
            return Task.FromException(failure);
        }, run, logger, CancellationToken.None);
        Assert.False(persisted);
        Assert.Equal(1, attempts);
        Assert.Equal(1, logger.EnablementChecks);
        Assert.Equal(enabled ? 1 : 0, logger.LogCalls);
        if (enabled)
        {
            Assert.Same(failure, logger.Failure);
            Assert.Equal(run, logger.State!.Single(value => value.Key == "RunId").Value);
        }
    }

    [Fact]
    public async Task SuccessfulPersistenceDoesNotConsultOrInvokeOptionalLogging()
    {
        var logger = new ProbeLogger(false);
        Assert.True(await CleanupDiagnostic.TryPersistAsync(_ => Task.CompletedTask,
            Guid.NewGuid(), logger, CancellationToken.None));
        Assert.Equal(0, logger.EnablementChecks);
        Assert.Equal(0, logger.LogCalls);
    }

    private sealed class ProbeLogger(bool enabled) : ILogger
    {
        internal int EnablementChecks { get; private set; }
        internal int LogCalls { get; private set; }
        internal Exception? Failure { get; private set; }
        internal IReadOnlyList<KeyValuePair<string, object?>>? State { get; private set; }
        public bool IsEnabled(LogLevel level)
        {
            Assert.Equal(LogLevel.Error, level);
            EnablementChecks++;
            return enabled;
        }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Assert.True(enabled, "A disabled diagnostic must not construct or dispatch a logger extension payload.");
            LogCalls++;
            Failure = exception;
            State = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state).ToArray();
        }
    }
}
