using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerTokenBudgetTests
{
    [Fact]
    public void RequiredLedgerCanUseMoreThanTheOldObserverByteCapWithoutFillingTheProviderWindow()
    {
        var details = Enumerable.Range(0, 80).Select(index => new PersistentGoalDetail(
            Guid.NewGuid(), index + 2, "progress", new string('x', 1000), null, false, 1)).ToArray();
        var state = new PersistentGoalState(1, 82, null, "Continue work",
            [new(Guid.NewGuid(), 1, null, "Complete authorized work", "active", 1, details, [])]);
        var ledger = PersistentGoalProjection.Create(Guid.NewGuid(), state, false);
        var budget = GoalLedgerStore.DefaultInputBudget(ledger, state, []);
        Assert.InRange(budget, 65_537, GoalLedgerSettings.MaxObserverInputBytes - 1);
        var prompt = GoalLedgerObserver.CreatePrompt(ledger, [], persistentState: state);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(prompt[1].Content!) > 65_536);
        Assert.Equal(16_384, GoalLedgerObserver.CompletionAllowance(262_144, 100_000, 8192));
        Assert.Equal(808, GoalLedgerObserver.CompletionAllowance(10_000, 1000, 8192));
    }

    [Theory]
    [InlineData(16384, 20480)]
    [InlineData(100, 125)]
    [InlineData(1, 2)]
    [InlineData(131072, 163840)]
    public void SpilloverTracksConfiguredTarget(int target, int ceiling) =>
        Assert.Equal(ceiling, new GoalLedgerBudget(target, 0, "measured").SpilloverTokens);

    private static ProviderConfig Provider => new(Guid.NewGuid(), Guid.NewGuid(), "Main", ProviderTypes.Vllm,
        new Uri("http://unused.invalid"), "selected-main-model", TimeSpan.FromSeconds(30), true, 0);

    [Fact]
    public async Task MeasuresActualGuidanceCarrierWithSelectedMainModelAndReusesUnchangedCounts()
    {
        var provider = Provider;
        var metrics = new Metrics();
        var meter = new GoalLedgerTokenBudget(provider, metrics, 100, NullLogger.Instance);
        var budget = await meter.MeasureAsync("ledger", "user", TestContext.Current.CancellationToken);
        Assert.Equal(8, budget.CurrentTokens); // prefix plus the two injected newlines; chat overhead cancels
        Assert.Equal(new[] { "user", "ledger\n\nuser" }, metrics.Requests.Select(request => request.Content));
        Assert.All(metrics.Requests, request => Assert.Same(provider, request.Provider));
        Assert.Same(budget, await meter.MeasureAsync("ledger", "user", TestContext.Current.CancellationToken));
        Assert.Equal(2, metrics.Requests.Count);
        Assert.Equal(9, (await meter.MeasureAsync("updated", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        Assert.Equal(3, metrics.Requests.Count); // unchanged user baseline reused
        await meter.MeasureAsync("updated", "steering", TestContext.Current.CancellationToken);
        Assert.Equal(5, metrics.Requests.Count);
    }

    [Theory]
    [InlineData(0, "used=0.0%; free=100.0%")]
    [InlineData(80, "used=80.0%; free=20.0%")]
    [InlineData(100, "used=100.0%; free=0.0%")]
    [InlineData(125, "used=125.0%; free=-25.0%")]
    public void BudgetStatisticsRemainTruthfulAboveTheAdvisoryMaximum(int current, string expected)
    {
        var budget = new GoalLedgerBudget(100, current, "measured");
        Assert.Contains(expected, budget.Instruction);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(budget.Instruction) <= GoalLedgerTokenBudget.MaximumInstructionBytes);
        var prompt = GoalLedgerObserver.CreatePrompt(null, [], budget: budget);
        Assert.Contains(budget.Instruction, prompt[0].Content);
        Assert.Contains("preserve", prompt[0].Content!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnsupportedOrFailedCountingReportsUnknownWithoutRetryingOrGuessing()
    {
        var unavailable = await new GoalLedgerTokenBudget(Provider, null, 16384, NullLogger.Instance)
            .MeasureAsync("ledger", "user", TestContext.Current.CancellationToken);
        Assert.Null(unavailable.CurrentTokens);
        Assert.Contains("maximum=16384", unavailable.Instruction);
        var metrics = new Metrics { Fail = true };
        var meter = new GoalLedgerTokenBudget(Provider, metrics, 16384, NullLogger.Instance);
        Assert.Null((await meter.MeasureAsync("ledger", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        Assert.Null((await meter.MeasureAsync("changed", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        Assert.Single(metrics.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MeasurementFailureDiagnosticHonorsEnabledLevelWithoutChangingFailureState(bool enabled)
    {
        var metrics = new Metrics { Fail = true };
        var logger = new MeasurementLogger(enabled);
        var meter = new GoalLedgerTokenBudget(Provider, metrics, 100, logger);
        var failed = await meter.MeasureAsync("ledger", "user", TestContext.Current.CancellationToken);
        Assert.Null(failed.CurrentTokens);
        Assert.Equal("main provider token measurement failed", failed.Status);
        Assert.Null((await meter.MeasureAsync("changed", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        Assert.Single(metrics.Requests);
        Assert.Equal(enabled ? 1 : 0, logger.Calls);
        Assert.True(logger.EnabledChecks > 0);
        if (enabled)
            Assert.Contains(nameof(ProviderUnavailableException), logger.LastMessage, StringComparison.Ordinal);
    }

    private sealed class MeasurementLogger(bool enabled) : ILogger
    {
        internal int Calls;
        internal int EnabledChecks;
        internal string LastMessage = "";
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel)
        {
            EnabledChecks++;
            return enabled && logLevel == LogLevel.Warning;
        }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Assert.True(enabled); // Extension calls themselves must be skipped when disabled.
            Assert.Equal(LogLevel.Warning, logLevel);
            Calls++;
            LastMessage = formatter(state, exception);
        }
    }

    [Fact]
    public async Task CallerCancellationIsNotTurnedIntoAnUnknownSuccess()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GoalLedgerTokenBudget(Provider, new Metrics(), 16384, NullLogger.Instance)
                .MeasureAsync("ledger", "user", cancellation.Token));
    }


    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public async Task AbsentProjectionCostsZeroWithoutAnyProviderRequest(string projection)
    {
        var metrics = new Metrics { Fail = true };
        var meter = new GoalLedgerTokenBudget(Provider, metrics, 100, NullLogger.Instance);
        var empty = await meter.MeasureAsync(projection, "user", TestContext.Current.CancellationToken);
        Assert.Equal(0, empty.CurrentTokens);
        Assert.Equal("empty", empty.Status);
        Assert.Same(empty, await meter.MeasureAsync(projection, "user", TestContext.Current.CancellationToken));
        Assert.Empty(metrics.Requests);
        Assert.Equal(0, (await new GoalLedgerTokenBudget(null, null, 100, NullLogger.Instance)
            .MeasureAsync(projection, "user", TestContext.Current.CancellationToken)).CurrentTokens);
    }

    [Fact]
    public async Task EmptyProjectionDoesNotInventNonemptyMeasurementsOrDiscardValidBaselines()
    {
        var metrics = new Metrics();
        var meter = new GoalLedgerTokenBudget(Provider, metrics, 100, NullLogger.Instance);
        await meter.MeasureAsync("ledger", "user", TestContext.Current.CancellationToken);
        Assert.Equal(0, (await meter.MeasureAsync("", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        await meter.MeasureAsync("other ledger", "user", TestContext.Current.CancellationToken);
        Assert.Equal(3, metrics.Requests.Count); // the unchanged user baseline remains valid
        await meter.MeasureAsync("", "new user", TestContext.Current.CancellationToken);
        await meter.MeasureAsync("other ledger", "new user", TestContext.Current.CancellationToken);
        Assert.Equal(5, metrics.Requests.Count); // a changed user must be recounted
    }

    [Fact]
    public async Task EmptyProjectionRemainsKnownAfterMeasurementFailure()
    {
        var metrics = new Metrics { Fail = true };
        var meter = new GoalLedgerTokenBudget(Provider, metrics, 100, NullLogger.Instance);
        Assert.Null((await meter.MeasureAsync("ledger", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        Assert.Equal(0, (await meter.MeasureAsync("", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        Assert.Null((await meter.MeasureAsync("other", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        Assert.Single(metrics.Requests);
    }

    [Fact]
    public async Task EmptyProjectionStillHonorsCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GoalLedgerTokenBudget(null, null, 100, NullLogger.Instance)
                .MeasureAsync("", "user", cancellation.Token));
    }

    [Fact]
    public async Task NativeFallbackIsExplicitBytesAndStillEnforcesConfiguredSpillover()
    {
        var meter = new GoalLedgerTokenBudget(Provider, null, 100, NullLogger.Instance, nativeBytePolicy: true);
        var measured = await meter.MeasureAsync("é😀", "task", TestContext.Current.CancellationToken);
        Assert.Equal(6, measured.CurrentTokens);
        Assert.Equal("utf8_bytes", measured.Unit);
        Assert.Contains("utf8_bytes", measured.Instruction);
        Assert.Equal(0, (await meter.MeasureAsync(" ", "task", TestContext.Current.CancellationToken)).CurrentTokens);
        var error = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => meter.ValidateAsync(
            GoalGuidanceTests.Ledger(new string('é', 100)), "task", TestContext.Current.CancellationToken));
        Assert.True(error.ProposalRejected);
        Assert.Contains("utf8_bytes", error.Message);
    }

    [Fact]
    public async Task BaselineAndCandidateIncludeSelectedInteractiveTemplateControls()
    {
        var metrics = new Metrics(); var options = new HarnessPromptMeasurementOptions("high");
        var meter = new GoalLedgerTokenBudget(Provider, metrics, 100, NullLogger.Instance, measurementOptions: options);
        Assert.Equal(38, (await meter.MeasureAsync("ledger", "user", TestContext.Current.CancellationToken)).CurrentTokens);
        Assert.Equal(2, metrics.Options.Count); Assert.All(metrics.Options, item => Assert.Same(options, item));
        await meter.MeasureAsync("updated", "user", TestContext.Current.CancellationToken);
        Assert.Equal(3, metrics.Options.Count); Assert.All(metrics.Options, item => Assert.Equal("high", item.ReasoningEffort));
    }

    private sealed class Metrics : IProviderPromptMetricsCapability
    {
        internal readonly List<(ProviderConfig Provider, string Content)> Requests = [];
        internal readonly List<HarnessPromptMeasurementOptions> Options = [];
        internal bool Fail;
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token)
            => throw new InvalidOperationException("Ledger injection must use main-conversation counting.");
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        {
            Assert.Empty(tools);
            Assert.Equal(HarnessToolChoice.Auto, choice);
            token.ThrowIfCancellationRequested();
            Assert.All(messages, message => Assert.True(message.Kind is HarnessMessageKind.User or HarnessMessageKind.GoalGuidance));
            var content = Assert.Single(GoalGuidance.ForProvider(messages)).Content!;
            Requests.Add((provider, content));
            if (Fail) throw new ProviderUnavailableException("Fixture unavailable");
            return Task.FromResult(10 + content.Length);
        }
        public async Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, HarnessPromptMeasurementOptions options, CancellationToken token)
        {
            Options.Add(options);
            var count = await CountPromptTokensAsync(provider, messages, choice, tools, token);
            return count + (options.ReasoningEffort == "high" && messages.Any(message => message.Kind == HarnessMessageKind.GoalGuidance) ? 30 : 0);
        }
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => throw new NotSupportedException();
    }
}
