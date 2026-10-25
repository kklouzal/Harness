using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// These opt-in checks exercise the actual inference transport. They do not
// establish exact prompt admission or compatibility-launcher availability.
public sealed class TensorFoldLiveProviderTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ConfiguredTensorFoldStreamsTextWithNativeTerminalUsageAndTimings()
    {
        var provider = ConfiguredProvider();
        using var factory = new RealHttpClientFactory();
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var received = new List<string>();

        var turn = await adapter.TurnExecutor.ExecuteTurnAsync(provider, new(
            [HarnessMessage.User("Reply with exactly OK.")], provider.Model,
            Tools: [], MaxCompletionTokens: 64, ThinkingTokenBudget: 0,
            ContentDeltaCallback: delta => { received.Add(delta); return ValueTask.CompletedTask; }),
            deadline.Token);

        Assert.Equal(HarnessFinishReason.Completed, turn.FinishReason);
        Assert.False(string.IsNullOrWhiteSpace(turn.AssistantContent));
        Assert.Equal(turn.AssistantContent, string.Concat(received));
        Assert.Empty(turn.ToolCalls);
        Assert.NotNull(turn.Usage);
        Assert.True(turn.Usage.PromptTokens > 0);
        Assert.True(turn.Usage.CompletionTokens > 0);
        Assert.NotNull(turn.ProviderMetrics);
        Assert.True(turn.ProviderMetrics.InputProcessingMilliseconds >= 0);
        Assert.True(turn.ProviderMetrics.GenerationMilliseconds >= 0);
        // Parallel CUDA returns phase durations without a decode_tps field.
        // Native throughput stays unknown when omitted; same-call arithmetic
        // and client observations occupy distinct fields with distinct meaning.
        Assert.True(turn.ProviderMetrics.OutputTokensPerSecond is null or >= 0);
        Assert.Equal(turn.Usage.PromptTokens, turn.ProviderMetrics.InputTokens);
        Assert.Equal(turn.Usage.CachedPromptTokens, turn.ProviderMetrics.CachedInputTokens);
        Assert.Equal(turn.Usage.CompletionTokens, turn.ProviderMetrics.OutputTokens);
        Assert.True(turn.ProviderMetrics.ClientTimeToFirstTokenMilliseconds >= 0);
        Assert.Equal(turn.ProviderMetrics.GenerationMilliseconds is > 0
            ? turn.Usage.CompletionTokens * 1000d / turn.ProviderMetrics.GenerationMilliseconds
            : null, turn.ProviderMetrics.DerivedOutputTokensPerSecond);
        Assert.Equal(turn.ProviderMetrics.InputProcessingMilliseconds is > 0
            && turn.Usage.CachedPromptTokens is long cached
                ? (turn.Usage.PromptTokens - cached) * 1000d / turn.ProviderMetrics.InputProcessingMilliseconds
                : null, turn.ProviderMetrics.DerivedInputTokensPerSecond);
        output.WriteLine("stream_transport_completed; prompt_tokens={0}; completion_tokens={1}; prefill_ms={2}; decode_ms={3}; decode_tps={4}",
            turn.Usage.PromptTokens, turn.Usage.CompletionTokens,
            turn.ProviderMetrics.InputProcessingMilliseconds, turn.ProviderMetrics.GenerationMilliseconds,
            turn.ProviderMetrics.OutputTokensPerSecond?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown");
    }

    [Fact]
    public async Task ConfiguredTensorFoldSubmitsOnlyNamedPrivateFunctionWithKnownUsage()
    {
        var provider = ConfiguredProvider();
        using var factory = new RealHttpClientFactory();
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var function = new HarnessFunctionDefinition("submit_result", "Submit the test result.",
            JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"value":{"type":"string","enum":["ok"]}},"required":["value"],"additionalProperties":false}
                """));

        var completion = await adapter.CompleteNonStreamingAsync(provider,
            [HarnessMessage.User("Call submit_result with value ok. Return only that function call.")],
            128, 0, 8192, HarnessPromptCaching.PreferReuse,
            new(EnableThinking: false, Function: function), deadline.Token);

        Assert.Equal(HarnessFinishReason.Completed, completion.FinishReason);
        Assert.NotNull(completion.FunctionCall);
        Assert.Equal("submit_result", completion.FunctionCall.Name);
        Assert.False(string.IsNullOrWhiteSpace(completion.FunctionCall.CallId));
        using var result = JsonDocument.Parse(completion.FunctionCall.ArgumentsJson);
        var value = Assert.Single(result.RootElement.EnumerateObject());
        Assert.Equal("value", value.Name);
        Assert.Equal("ok", value.Value.GetString());
        Assert.NotNull(completion.Usage);
        Assert.True(completion.Usage.PromptTokens > 0);
        Assert.True(completion.Usage.CompletionTokens > 0);
        output.WriteLine("private_function_transport_completed; prompt_tokens={0}; completion_tokens={1}; total_tokens={2}",
            completion.Usage.PromptTokens, completion.Usage.CompletionTokens, completion.Usage.TotalTokens);
    }

    private static ProviderConfig ConfiguredProvider()
    {
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_TENSORFOLD_BASE_URL and HARNESS_TEST_TENSORFOLD_MODEL for bounded real inference transport checks.");
        Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl),
            "TensorFold live-test endpoint must be an absolute HTTP(S) base URL without credentials, query, or fragment.");
        Assert.True(ProviderResultContract.ValidText(model, ProviderConfig.MaxModelLength),
            "TensorFold live-test model must be a valid trim-stable model identity.");
        return new(Guid.NewGuid(), Guid.NewGuid(), "TensorFold transport live test",
            ProviderTypes.TensorFold, baseUrl!, model!, TimeSpan.FromSeconds(60), true, 0,
            ConfigurationJson: ThinkingTestConfiguration.Boolean);
    }

    private sealed class RealHttpClientFactory : IHttpClientFactory, IDisposable
    {
        private readonly List<HttpClient> clients = [];

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(OpenAiChatTransport.HttpClientName, name);
            var client = new HttpClient(new InferenceOnlyHandler()) { Timeout = Timeout.InfiniteTimeSpan };
            clients.Add(client);
            return client;
        }

        public void Dispose()
        {
            foreach (var client in clients) client.Dispose();
            clients.Clear();
        }
    }

    private sealed class InferenceOnlyHandler() : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/v1/chat/completions", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
