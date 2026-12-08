using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalProgressSummarizerTests
{
    [Fact]
    public async Task RuntimeReasoningSelectionIsFreshAndMatchesExactCounting()
    {
        var runtime = new MutableRuntimeSettingsAccessor
        { Value = new(4096, 900, 3600, 3, 4096, 8192, 0, CompactionEnableThinking: true) };
        var adapter = new SummaryAdapter { ExpectedThinking = true };
        var service = new GoalProgressSummarizer(new SummaryRegistry(adapter.Provider), new([adapter]), runtime);
        Assert.Equal("summarized", (await service.CompleteAsync(adapter.Provider, Selection(), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Result.Status);
        runtime.Value = runtime.Value with { CompactionEnableThinking = false, GoalLedgerEnableThinking = true };
        adapter.ExpectedThinking = false;
        Assert.Equal("summarized", (await service.CompleteAsync(adapter.Provider, Selection(), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Result.Status);
        Assert.Equal(2, adapter.Calls);
    }

    [Fact]
    public async Task SuppliedRuntimeSnapshotAvoidsAnotherSettingsRead()
    {
        var runtime = new CountingRuntimeSettingsAccessor(new(
            4096, 900, 3600, 3, 4096, 8192, 7, CompactionEnableThinking: true));
        var adapter = new SummaryAdapter { ExpectedThinking = false };
        var service = new GoalProgressSummarizer(
            new SummaryRegistry(adapter.Provider), new([adapter]), runtime);

        var snapshot = runtime.Value with { CompactionEnableThinking = false };
        var result = await service.CompleteAsync(adapter.Provider, Selection(),
            TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken, snapshot);

        Assert.Equal("summarized", result.Result.Status);
        Assert.Equal(0, runtime.Reads);
        Assert.Equal(1, adapter.Calls);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(1024)]
    [InlineData(800)]
    [InlineData(1537)]
    public async Task CompleteOversizedWordingReturnsWithoutTruncationOrAnotherCall(int length)
    {
        var adapter = new SummaryAdapter { Text = new string('x', length - " Verification is still incomplete.".Length) + " Verification is still incomplete." };
        var registry = new SummaryRegistry(adapter.Provider);
        var service = new GoalProgressSummarizer(registry, new([adapter]));
        var provider = await service.ResolveAsync(adapter.Provider.OwnerUserId!.Value, TestContext.Current.CancellationToken);
        Assert.Same(adapter.Provider, provider);
        var result = await service.CompleteAsync(provider!, Selection(), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("summarized", result.Result.Status);
        Assert.Equal(adapter.Text, result.Result.Summary);
        Assert.EndsWith("Verification is still incomplete.", result.Result.Summary);
        Assert.Equal(1, adapter.Calls);
        Assert.Equal(new HarnessTextUsage(100, 20, 120), result.Usage);
        Assert.Equal(1, registry.CompactionResolutions);
    }

    [Theory]
    [InlineData("output_limit")]
    [InlineData("empty")]
    [InlineData("too_large")]
    [InlineData("unknown_usage")]
    [InlineData("wrong_prompt_usage")]
    [InlineData("excessive_completion_usage")]
    [InlineData("tool_call")]
    [InlineData("network")]
    public async Task FailedSummaryReturnsAUsableFailureWithoutRetryingOrApplying(string scenario)
    {
        var adapter = new SummaryAdapter { Scenario = scenario };
        var service = new GoalProgressSummarizer(new SummaryRegistry(adapter.Provider), new([adapter]));
        var result = await service.CompleteAsync(adapter.Provider, Selection(), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("unavailable", result.Result.Status);
        Assert.Null(result.Result.Summary);
        Assert.Null(result.Result.CharacterCount);
        Assert.Equal(1, adapter.Calls);
        Assert.DoesNotContain("PRIVATE", result.Result.Note);
    }

    [Fact]
    public async Task ParserRejectionStillAttributesKnownUsageToTheSummaryCall()
    {
        var adapter = new SummaryAdapter { Scenario = "parser" };
        var result = await new GoalProgressSummarizer(new SummaryRegistry(adapter.Provider), new([adapter]))
            .CompleteAsync(adapter.Provider, Selection(), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("unavailable", result.Result.Status);
        Assert.Equal(new HarnessTextUsage(100, 20, 120), result.Usage);
    }

    [Fact]
    public async Task MissingCapacityAndExpiredAllowanceSpendNoGeneration()
    {
        var adapter = new SummaryAdapter { MaximumContext = 1000 };
        var service = new GoalProgressSummarizer(new SummaryRegistry(adapter.Provider), new([adapter]));
        Assert.Equal("unavailable", (await service.CompleteAsync(adapter.Provider, Selection(), TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Result.Status);
        Assert.Equal(0, adapter.Calls);
        adapter.MaximumContext = 32768;
        var metadataCalls = adapter.MetadataCalls;
        Assert.Equal("unavailable", (await service.CompleteAsync(adapter.Provider, Selection(), TimeSpan.Zero, TestContext.Current.CancellationToken)).Result.Status);
        Assert.Equal(metadataCalls, adapter.MetadataCalls);
        Assert.Equal(0, adapter.Calls);
    }

    [Fact]
    public async Task LocalTimeoutDefersOptimizationButCallerCancellationPropagates()
    {
        var adapter = new SummaryAdapter { Scenario = "wait" };
        var service = new GoalProgressSummarizer(new SummaryRegistry(adapter.Provider), new([adapter]));
        var result = await service.CompleteAsync(adapter.Provider, Selection(), TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);
        Assert.Equal("unavailable", result.Result.Status);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CompleteAsync(adapter.Provider, Selection(), TimeSpan.FromSeconds(5), cancellation.Token));
        Assert.Equal(1, adapter.Calls);
    }

    [Fact]
    public async Task ResolutionUsesCompactionSelectionAndRejectsWrongOwnerOrDisabledProvider()
    {
        var adapter = new SummaryAdapter();
        foreach (var provider in new ProviderConfig?[] { null, adapter.Provider with { Enabled = false }, adapter.Provider with { OwnerUserId = Guid.NewGuid() } })
        {
            var registry = new SummaryRegistry(provider);
            var service = new GoalProgressSummarizer(registry, new([adapter]));
            Assert.Null(await service.ResolveAsync(adapter.Provider.OwnerUserId!.Value, TestContext.Current.CancellationToken));
            Assert.Equal(1, registry.CompactionResolutions);
        }
        Assert.Equal(0, adapter.Calls);
    }

    [Theory]
    [InlineData("unpersistable", true)]
    [InlineData("invalid_function_envelope", true)]
    [InlineData("invalid_usage_total", false)]
    [InlineData("negative_usage", false)]
    public async Task InvalidResultContentDoesNotEraseConsistentUsageOrInventInvalidUsage(string scenario, bool usageKnown)
    {
        var adapter = new SummaryAdapter { Scenario = scenario };
        var result = await new GoalProgressSummarizer(new SummaryRegistry(adapter.Provider), new([adapter]))
            .CompleteAsync(adapter.Provider, Selection(), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("unavailable", result.Result.Status);
        Assert.Null(result.Result.Summary);
        if (usageKnown) Assert.Equal(new HarnessTextUsage(100, 20, 120), result.Usage);
        else Assert.Null(result.Usage);
        Assert.DoesNotContain("PRIVATE", result.Result.Note);
        Assert.Equal(1, adapter.Calls);
    }

    private static GoalSummarySelection Selection() => GoalProgressSummary.Select(GoalProgressSummaryTests.State(), ["d2", "d3"]);

    private sealed class CountingRuntimeSettingsAccessor(RuntimeSettings value) : IRuntimeSettingsAccessor
    {
        internal RuntimeSettings Value { get; } = value;
        internal int Reads { get; private set; }
        public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            return Task.FromResult(Value);
        }
    }

    private sealed class SummaryRegistry(ProviderConfig? selected) : IProviderRegistryReader
    {
        internal int CompactionResolutions { get; private set; }
        public Task<ProviderConfig?> GetAsync(Guid owner, Guid id, CancellationToken token) => throw new InvalidOperationException("No arbitrary provider lookup is needed.");
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid owner, CancellationToken token) => throw new InvalidOperationException("Compaction fallback belongs to the registry, not this feature.");
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid owner, CancellationToken token)
        { CompactionResolutions++; return Task.FromResult(selected); }
    }

    private sealed class SummaryAdapter : IProviderPlugin, IProviderPromptMetricsCapability, IProviderTextCompletionCapability
    {
        internal ProviderConfig Provider { get; } = new(Guid.NewGuid(), Guid.NewGuid(), "Summary", "test-summary",
            new Uri("http://summary.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0);
        public ProviderPluginDescriptor Descriptor { get; } = new("test-summary", "Summary test",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion, []);
        internal bool ExpectedThinking { get; set; }
        private HarnessTextCompletionOptions? countedOptions;
        internal string Scenario { get; init; } = "success";
        internal string Text { get; init; } = "The fix is implemented. Targeted tests pass; live verification is pending.";
        internal int MaximumContext { get; set; } = 32768;
        internal int Calls { get; private set; }
        internal int MetadataCalls { get; private set; }
        private IReadOnlyList<HarnessMessage>? counted;
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => GetOrchestrationMetadataAsync(provider, token);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token)
        {
            MetadataCalls++;
            return Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, MaximumContext), new(ProviderCompatibilityState.Compatible, null)));
        }
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice, CancellationToken token) => throw new InvalidOperationException("No foreground tools.");
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) => throw new InvalidOperationException("Explicit options required.");
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessTextCompletionOptions options, CancellationToken token)
        {
            countedOptions = options;
            Assert.Equal(ExpectedThinking, options.EnableThinking); Assert.Null(options.Function); Assert.Null(options.AdditionalFunction); Assert.Null(options.JsonSchema);
            if (ExpectedThinking)
                Assert.Equal(ReasoningBudgetPolicy.For(HarnessReasoningWorkload.GoalLedger, MaximumContext), options.ThinkingTokenBudget);
            else
                Assert.Null(options.ThinkingTokenBudget);
            Assert.Equal(2, messages.Count);
            counted = messages;
            return Task.FromResult(100);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maximum, double? temperature, int bytes, HarnessPromptCaching caching, CancellationToken token) => throw new InvalidOperationException("Explicit options required.");
        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maximum, double? temperature, int bytes, HarnessPromptCaching caching, HarnessTextCompletionOptions options, CancellationToken token)
        {
            Calls++;
            Assert.Same(counted, messages); Assert.Equal(countedOptions, options with { Attribution = null });
            Assert.Equal(ReasoningBudgetPolicy.CompletionAllowance(
                GoalProgressSummary.CompletionTokens, options.ThinkingTokenBudget), maximum);
            Assert.Equal(GoalProgressSummary.MaximumProviderResponseBytes, bytes);
            if (Scenario == "wait") await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (Scenario == "network") throw new ProviderUnavailableException("PRIVATE diagnostic");
            if (Scenario == "parser") throw new ProviderTextCompletionException("null_content", HarnessFinishReason.Completed, new(100, 20, 120));
            var content = Scenario == "empty" ? "   " : Scenario == "too_large" ? new string('x', 4097)
                : Scenario == "unpersistable" ? "PRIVATE\0unpersistable" : Text;
            return new(content, Scenario == "output_limit" ? HarnessFinishReason.OutputLimit : HarnessFinishReason.Completed,
                Scenario == "unknown_usage" ? null : Scenario == "invalid_usage_total" ? new(100, 20, 121)
                    : Scenario == "negative_usage" ? new(-1, 20, 19) : Scenario == "wrong_prompt_usage" ? new(101, 20, 121)
                    : Scenario == "excessive_completion_usage" ? new(100, 2049, 2149) : new(100, 20, 120),
                Scenario == "tool_call" ? new("call", "exec", content)
                    : Scenario == "invalid_function_envelope" ? new("call", "exec", "different private arguments") : null);
        }
    }
}
