using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderOptionContractTests
{
    [Fact]
    public async Task EmptyOptionsPreserveBasicCountingAndCompletionDispatch()
    {
        var adapter = new BasicAdapter();
        IProviderPromptMetricsCapability metrics = adapter;
        IProviderTextCompletionCapability completion = adapter;
        var provider = Provider();
        HarnessMessage[] messages = [HarnessMessage.User("Continue")];
        var options = new HarnessTextCompletionOptions(null);
        using var cancellation = new CancellationTokenSource();

        Assert.Equal(17, await metrics.CountPlainPromptTokensAsync(
            provider, messages, options, cancellation.Token));
        Assert.Same(provider, adapter.Provider);
        Assert.Same(messages, adapter.Messages);
        Assert.Equal(cancellation.Token, adapter.CancellationToken);
        var result = await completion.CompleteNonStreamingAsync(
            provider, messages, 25, 0.5, 4096, HarnessPromptCaching.NoReuse,
            options, cancellation.Token);

        Assert.Equal("completed", result.Content);
        Assert.Equal(1, adapter.PlainCounts);
        Assert.Equal(1, adapter.Completions);
        Assert.Same(provider, adapter.Provider);
        Assert.Same(messages, adapter.Messages);
        Assert.Equal(cancellation.Token, adapter.CancellationToken);
        Assert.Equal((25, (double?)0.5, 4096, HarnessPromptCaching.NoReuse), adapter.CompletionArguments);
    }

    [Theory]
    [InlineData("thinking-on")]
    [InlineData("thinking-off")]
    [InlineData("schema")]
    [InlineData("function")]
    [InlineData("additional-function")]
    [InlineData("paired-functions")]
    [InlineData("unlimited-budget")]
    [InlineData("zero-budget")]
    [InlineData("positive-budget")]
    [InlineData("foreground-lane")]
    public async Task ExplicitCompletionOptionsCannotFallThroughToBasicOverloads(string control)
    {
        var adapter = new BasicAdapter();
        IProviderPromptMetricsCapability metrics = adapter;
        IProviderTextCompletionCapability completion = adapter;
        var provider = Provider();
        HarnessMessage[] messages = [HarnessMessage.User("Continue")];
        var options = Options(control);

        var countError = await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() =>
            metrics.CountPlainPromptTokensAsync(provider, messages, options, CancellationToken.None));
        var completionError = await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() =>
            completion.CompleteNonStreamingAsync(provider, messages, 25, null, 4096,
                HarnessPromptCaching.PreferReuse, options, CancellationToken.None));

        Assert.Contains(provider.Type, countError.Message, StringComparison.Ordinal);
        Assert.Contains(provider.Type, completionError.Message, StringComparison.Ordinal);
        Assert.Equal(0, adapter.PlainCounts);
        Assert.Equal(0, adapter.Completions);
    }

    [Fact]
    public async Task NullOptionsFailAtTheDefaultInterfaceBoundary()
    {
        var adapter = new BasicAdapter();
        IProviderPromptMetricsCapability metrics = adapter;
        IProviderTextCompletionCapability completion = adapter;
        var provider = Provider();
        HarnessMessage[] messages = [HarnessMessage.User("Continue")];

        await Assert.ThrowsAsync<ArgumentNullException>(() => metrics.CountPromptTokensAsync(
            provider, messages, HarnessToolChoice.Auto, HarnessToolCatalog.All, null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => metrics.CountPlainPromptTokensAsync(
            provider, messages, null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => completion.CompleteNonStreamingAsync(
            provider, messages, 25, null, 4096, HarnessPromptCaching.PreferReuse,
            null!, CancellationToken.None));

        Assert.Equal(0, adapter.ToolCounts);
        Assert.Equal(0, adapter.PlainCounts);
        Assert.Equal(0, adapter.Completions);
    }

    [Fact]
    public async Task EmptyInteractiveOptionsPreserveCatalogAndRequiredChoice()
    {
        var adapter = new BasicAdapter();
        IProviderPromptMetricsCapability metrics = adapter;

        Assert.Equal(19, await metrics.CountPromptTokensAsync(
            Provider(), [HarnessMessage.User("Continue")], HarnessToolChoice.Required,
            HarnessToolCatalog.All, new HarnessPromptMeasurementOptions(), CancellationToken.None));

        Assert.Equal(1, adapter.ToolCounts);
        Assert.Equal(HarnessToolChoice.Required, adapter.ToolChoice);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("high")]
    public async Task ExplicitInteractiveEffortCannotFallThroughToBasicCounting(string effort)
    {
        var adapter = new BasicAdapter();
        IProviderPromptMetricsCapability metrics = adapter;

        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => metrics.CountPromptTokensAsync(
            Provider(), [HarnessMessage.User("Continue")], HarnessToolChoice.Auto,
            HarnessToolCatalog.All, new HarnessPromptMeasurementOptions(effort), CancellationToken.None));

        Assert.Equal(0, adapter.ToolCounts);
    }

    [Fact]
    public async Task EmptyInteractiveOptionsRetainSelectedToolRejection()
    {
        var adapter = new BasicAdapter();
        IProviderPromptMetricsCapability metrics = adapter;

        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => metrics.CountPromptTokensAsync(
            Provider(), [HarnessMessage.User("Continue")], HarnessToolChoice.Auto,
            [], new HarnessPromptMeasurementOptions(), CancellationToken.None));

        Assert.Equal(0, adapter.ToolCounts);
    }

    [Fact]
    public async Task ExplicitOptionsReachAdaptersThatImplementTheContract()
    {
        var adapter = new ExplicitAdapter();
        IProviderPromptMetricsCapability metrics = adapter;
        IProviderTextCompletionCapability completion = adapter;
        var provider = Provider();
        HarnessMessage[] messages = [HarnessMessage.User("Continue")];
        var options = Options("paired-functions") with
        {
            EnableThinking = false,
            ThinkingTokenBudget = 0,
            RequestLane = HarnessProviderRequestLane.ForegroundConversation
        };

        Assert.Equal(23, await metrics.CountPlainPromptTokensAsync(
            provider, messages, options, CancellationToken.None));
        Assert.Equal("explicit", (await completion.CompleteNonStreamingAsync(
            provider, messages, 25, null, 4096, HarnessPromptCaching.PreferReuse,
            options, CancellationToken.None)).Content);

        Assert.Same(options, adapter.CountOptions);
        Assert.Same(options, adapter.CompletionOptions);
        Assert.Equal(0, adapter.PlainCounts);
        Assert.Equal(0, adapter.Completions);
    }

    private static HarnessTextCompletionOptions Options(string control)
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var function = new HarnessFunctionDefinition("submit", "Submit result.", schema);
        var helper = new HarnessFunctionDefinition("summarize", "Summarize evidence.", schema);
        return control switch
        {
            "thinking-on" => new(true),
            "thinking-off" => new(false),
            "schema" => new(null, JsonSchema: new("result", schema)),
            "function" => new(null, Function: function),
            "additional-function" => new(null, AdditionalFunction: helper),
            "paired-functions" => new(null, Function: function, AdditionalFunction: helper),
            "unlimited-budget" => new(null, ThinkingTokenBudget: -1),
            "zero-budget" => new(null, ThinkingTokenBudget: 0),
            "positive-budget" => new(null, ThinkingTokenBudget: 1),
            "foreground-lane" => new(null, RequestLane: HarnessProviderRequestLane.ForegroundConversation),
            _ => throw new ArgumentOutOfRangeException(nameof(control))
        };
    }

    private static ProviderConfig Provider() => new(
        Guid.NewGuid(), Guid.NewGuid(), "Test", "test", null, "model",
        TimeSpan.FromSeconds(10), true, 0);

    private class BasicAdapter : IProviderPromptMetricsCapability, IProviderTextCompletionCapability
    {
        internal int PlainCounts;
        internal int ToolCounts;
        internal int Completions;
        internal ProviderConfig? Provider;
        internal IReadOnlyList<HarnessMessage>? Messages;
        internal CancellationToken CancellationToken;
        internal HarnessToolChoice ToolChoice;
        internal (int Tokens, double? Temperature, int Bytes, HarnessPromptCaching Caching) CompletionArguments;

        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CountPromptTokensAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice, CancellationToken cancellationToken)
        {
            ToolCounts++;
            ToolChoice = toolChoice;
            return Task.FromResult(19);
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, CancellationToken cancellationToken)
        {
            PlainCounts++;
            Provider = provider;
            Messages = messages;
            CancellationToken = cancellationToken;
            return Task.FromResult(17);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature,
            int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken)
        {
            Completions++;
            Provider = provider;
            Messages = messages;
            CancellationToken = cancellationToken;
            CompletionArguments = (maxCompletionTokens, temperature, maxResponseBytes, promptCaching);
            return Task.FromResult(new HarnessTextCompletion("completed", HarnessFinishReason.Completed, null));
        }
    }

    private sealed class ExplicitAdapter : BasicAdapter,
        IProviderPromptMetricsCapability, IProviderTextCompletionCapability
    {
        internal HarnessTextCompletionOptions? CountOptions;
        internal HarnessTextCompletionOptions? CompletionOptions;

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, HarnessTextCompletionOptions options,
            CancellationToken cancellationToken)
        {
            CountOptions = options;
            return Task.FromResult(23);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, int maxCompletionTokens, double? temperature,
            int maxResponseBytes, HarnessPromptCaching promptCaching, HarnessTextCompletionOptions options,
            CancellationToken cancellationToken)
        {
            CompletionOptions = options;
            return Task.FromResult(new HarnessTextCompletion("explicit", HarnessFinishReason.Completed, null));
        }
    }
}
