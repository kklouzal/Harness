using System.Net;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class TensorFoldProviderAdapterTests
{
    [Theory]
    [InlineData("http://provider.invalid/prefix/")]
    [InlineData("http://provider.invalid/prefix/v1/")]
    public async Task StreamingTurnPreservesSelectedToolsReasoningAndUsage(string endpoint)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) =>
        {
            Assert.Equal("/prefix/v1/chat/completions", request.RequestUri!.AbsolutePath);
            return Task.FromResult(TensorFoldTestHttpClientFactory.Sse(
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"inspect\"},\"finish_reason\":null}]}\n\n"
                + "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\",\"tool_calls\":[{\"index\":0,\"id\":\"call_lookup\",\"type\":\"function\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{}\"}}]},\"finish_reason\":null}]}\n\n"
                + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":3,\"total_tokens\":11,\"prompt_tokens_details\":{\"cached_tokens\":4}},\"tensorfold\":{\"prefill_s\":1.2,\"decode_s\":0.5,\"decode_tps\":20}}\n\n"
                + "data: [DONE]\n\n"));
        });
        var adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider(endpoint)
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        var content = new List<string>();
        var reasoning = new List<string>();
        IReadOnlyList<HarnessToolDefinition> tools = [new("lookup", "Look up a record.",
            JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\",\"properties\":{}}"))];

        var turn = await adapter.TurnExecutor.ExecuteTurnAsync(provider, new(
            [HarnessMessage.User("Find the record.")], provider.Model,
            Tools: tools, MaxCompletionTokens: 128, ToolChoice: HarnessToolChoice.Required,
            ContentDeltaCallback: delta => { content.Add(delta); return ValueTask.CompletedTask; },
            ReasoningDeltaCallback: delta => { reasoning.Add(delta); return ValueTask.CompletedTask; }),
            TestContext.Current.CancellationToken);

        Assert.Equal("answer", turn.AssistantContent);
        Assert.Equal("inspect", turn.ReasoningContent);
        Assert.Equal(["answer"], content);
        Assert.Equal(["inspect"], reasoning);
        Assert.Equal(new HarnessToolCall("call_lookup", "lookup", "{}"), Assert.Single(turn.ToolCalls));
        Assert.Equal(new HarnessTurnUsage(8, 3, 4), turn.Usage);
        Assert.Equal(1200, turn.ProviderMetrics!.InputProcessingMilliseconds);
        Assert.Equal(500, turn.ProviderMetrics.GenerationMilliseconds);
        Assert.Equal(20, turn.ProviderMetrics.OutputTokensPerSecond);
        var request = Assert.Single(factory.Requests);
        using var payload = JsonDocument.Parse(request.Body!);
        Assert.Equal("selected-model", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal(128, payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
        Assert.True(payload.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal("lookup", Assert.Single(payload.RootElement.GetProperty("tools").EnumerateArray())
            .GetProperty("function").GetProperty("name").GetString());
        Assert.True(payload.RootElement.GetProperty("return_progress").GetBoolean());
        Assert.False(payload.RootElement.TryGetProperty("priority", out _));
        Assert.False(payload.RootElement.TryGetProperty("id_slot", out _));
        Assert.False(payload.RootElement.TryGetProperty("seed", out _));
    }

    // Owner decision 2026-10-15: every non-foreground lane is TensorFold background
    // priority. Background streams can yield and replay, so only foreground streams
    // request prompt progress (production 0.6.x ignores both fields).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingLaneSelectsPriorityAndPromptProgress(bool background)
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(TensorFoldTestHttpClientFactory.Sse(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}],\"prompt_progress\":{\"total\":12,\"cache\":4,\"processed\":4,\"time_ms\":0}}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}],\"prompt_progress\":{\"total\":12,\"cache\":4,\"processed\":12,\"time_ms\":15000}}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":1,\"total_tokens\":13}}\n\n"
            + "data: [DONE]\n\n")));
        var adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider() with { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        var progress = new List<HarnessProviderProgress>();

        var turn = await adapter.TurnExecutor.ExecuteTurnAsync(provider, new(
            [HarnessMessage.User("hello")], provider.Model, Tools: [], MaxCompletionTokens: 16,
            ProviderProgressCallback: item => { progress.Add(item); return ValueTask.CompletedTask; },
            RequestLane: background ? HarnessProviderRequestLane.BackgroundMaintenance
                : HarnessProviderRequestLane.ForegroundConversation),
            TestContext.Current.CancellationToken);

        Assert.Equal("answer", turn.AssistantContent);
        Assert.Equal([4L, 12L], progress.Select(item => item.ProcessedInputTokens));
        Assert.Equal(15000, progress[1].ElapsedMilliseconds);
        using var payload = JsonDocument.Parse(Assert.Single(factory.Requests).Body!);
        Assert.Equal(!background, payload.RootElement.TryGetProperty("return_progress", out var requested)
            && requested.GetBoolean());
        Assert.Equal(background, payload.RootElement.TryGetProperty("priority", out var priority)
            && priority.GetString() == "background");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(nameof(HarnessProviderRequestLane.BackgroundMaintenance))]
    [InlineData(nameof(HarnessProviderRequestLane.ForegroundConversation))]
    public async Task NonStreamingCompletionPriorityFollowsItsLane(string? laneName)
    {
        HarnessProviderRequestLane? lane = laneName is null ? null : Enum.Parse<HarnessProviderRequestLane>(laneName);
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(TensorFoldTestHttpClientFactory.Json(
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}],"
            + "\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}")));
        IProviderTextCompletionCapability adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider();

        var completion = lane is { } selected
            ? await adapter.CompleteNonStreamingAsync(provider, [HarnessMessage.User("hello")], 16, 0, 4096,
                HarnessPromptCaching.NoReuse, new(EnableThinking: null, RequestLane: selected),
                TestContext.Current.CancellationToken)
            : await adapter.CompleteNonStreamingAsync(provider, [HarnessMessage.User("hello")], 16, 0, 4096,
                HarnessPromptCaching.NoReuse, TestContext.Current.CancellationToken);

        Assert.Equal("ok", completion.Content);
        using var payload = JsonDocument.Parse(Assert.Single(factory.Requests).Body!);
        Assert.Equal(lane != HarnessProviderRequestLane.ForegroundConversation,
            payload.RootElement.TryGetProperty("priority", out var priority) && priority.GetString() == "background");
        Assert.False(payload.RootElement.TryGetProperty("return_progress", out _));
        Assert.Equal("selected-model", payload.RootElement.GetProperty("model").GetString());
    }

    // A retry's explicit seed replaces TensorFold's prompt-derived one on the wire.
    [Fact]
    public async Task StreamingTurnSendsAnExplicitSamplingSeed()
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(TensorFoldTestHttpClientFactory.Sse(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":1,\"total_tokens\":9}}\n\n"
            + "data: [DONE]\n\n")));
        var adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider("http://provider.invalid/prefix/")
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };

        Assert.True(adapter.TurnExecutor.SupportsSamplingSeed);
        await adapter.TurnExecutor.ExecuteTurnAsync(provider, new(
            [HarnessMessage.User("Hello.")], provider.Model, Tools: [], MaxCompletionTokens: 16,
            SamplingSeed: 1234567), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.TurnExecutor.ExecuteTurnAsync(provider, new(
            [HarnessMessage.User("Hello.")], provider.Model, Tools: [], MaxCompletionTokens: 16,
            SamplingSeed: -1), TestContext.Current.CancellationToken));

        using var payload = JsonDocument.Parse(Assert.Single(factory.Requests).Body!);
        Assert.Equal(1234567, payload.RootElement.GetProperty("seed").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateFunctionCompletionHonorsOnlySelectedSubmissionAndContainsWrongCalls(bool wrongCall)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) =>
        {
            Assert.Equal("/prefix/v1/chat/completions", request.RequestUri!.AbsolutePath);
            var functionName = wrongCall ? "exec" : "submit_result";
            return Task.FromResult(TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new
            {
                choices = new[] { new { index = 0, finish_reason = "tool_calls", message = new
                {
                    role = "assistant", content = (string?)null,
                    tool_calls = new[] { new { id = "call_result", type = "function", function = new
                    { name = functionName, arguments = "{\"value\":\"yes\"}" } } }
                } } },
                usage = new { prompt_tokens = 7, completion_tokens = 3, total_tokens = 10 }
            })));
        });
        IProviderTextCompletionCapability adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var function = new HarnessFunctionDefinition("submit_result", "Submit a bounded result.",
            JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"value":{"type":"string"}},"required":["value"],"additionalProperties":false}
                """));
        Task<HarnessTextCompletion> CompleteAsync() => adapter.CompleteNonStreamingAsync(
            TensorFoldContextServiceTests.Provider(), [HarnessMessage.User("Return the result.")],
            128, 0, 8192, HarnessPromptCaching.PreferReuse,
            new(EnableThinking: null, Function: function), TestContext.Current.CancellationToken);

        if (wrongCall)
        {
            var failure = await Assert.ThrowsAsync<ProviderFunctionSubmissionException>(CompleteAsync);
            Assert.Equal("unexpected_call", failure.FailureCategory);
            Assert.Equal(new HarnessTextUsage(7, 3, 10), failure.Usage);
        }
        else
        {
            var completion = await CompleteAsync();
            Assert.Equal("{\"value\":\"yes\"}", completion.Content);
            Assert.Equal("submit_result", completion.FunctionCall!.Name);
            Assert.Equal("call_result", completion.FunctionCall.CallId);
            Assert.Equal(new HarnessTextUsage(7, 3, 10), completion.Usage);
        }
        using var payload = JsonDocument.Parse(Assert.Single(factory.Requests).Body!);
        Assert.Equal("submit_result", Assert.Single(payload.RootElement.GetProperty("tools").EnumerateArray())
            .GetProperty("function").GetProperty("name").GetString());
        Assert.False(payload.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.False(payload.RootElement.TryGetProperty("response_format", out _));
        Assert.False(payload.RootElement.GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task CompletionHttpFailuresPreserveTransientStatus(HttpStatusCode status)
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) =>
        {
            var refusal = TensorFoldTestHttpClientFactory.Json("{}", status);
            refusal.Headers.RetryAfter = new(TimeSpan.FromSeconds(7));
            return Task.FromResult(refusal);
        });
        IProviderTextCompletionCapability adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());

        var error = await Assert.ThrowsAsync<ProviderTransientCompletionException>(() =>
            adapter.CompleteNonStreamingAsync(TensorFoldContextServiceTests.Provider(),
                [HarnessMessage.User("hello")], 16, null, 8192, HarnessPromptCaching.PreferReuse,
                TestContext.Current.CancellationToken));

        Assert.Contains($"HTTP {(int)status}", error.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(7), error.RetryAfter);
        Assert.Single(factory.Requests);
    }

    [Fact]
    public async Task CallerCancellationRemainsCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var factory = new TensorFoldTestHttpClientFactory((_, token) =>
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Cancelled provider work must not complete.");
        });
        IProviderTextCompletionCapability adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.CompleteNonStreamingAsync(
            TensorFoldContextServiceTests.Provider(), [HarnessMessage.User("hello")],
            16, null, 8192, HarnessPromptCaching.PreferReuse, cancelled.Token));
    }

    internal static TensorFoldProviderAdapter CreateAdapter(
        IHttpClientFactory factory, ThinkingControlDiscovery? discovery = null) =>
        new(TensorFoldContextServiceTests.CreateService(factory, discovery), new(factory), new(factory, discovery),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));

    [Theory]
    [InlineData(-1, null, true)]
    [InlineData(0, null, false)]
    [InlineData(32, 32, true)]
    public async Task NativeThinkingBudgetsPreservePromptCountingAndGenerationPolicy(
        int budget, int? nativeBudget, bool thinkingEnabled)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/prefix/v1/tokenize"
                ? TensorFoldTestHttpClientFactory.TokenCount(17)
                : TensorFoldTestHttpClientFactory.Json("""
                    {"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"summary"}}],"usage":{"prompt_tokens":17,"completion_tokens":2,"total_tokens":19}}
                    """)));
        var adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider()
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        IReadOnlyList<HarnessMessage> messages = [HarnessMessage.User("Summarize the result.")];
        var options = new HarnessTextCompletionOptions(EnableThinking: true, ThinkingTokenBudget: budget);

        Assert.Equal(17, await adapter.CountPlainPromptTokensAsync(provider, messages, options,
            TestContext.Current.CancellationToken));
        Assert.Equal("summary", (await adapter.CompleteNonStreamingAsync(provider, messages,
            128, 0, 8192, HarnessPromptCaching.PreferReuse, options,
            TestContext.Current.CancellationToken)).Content);

        Assert.Equal(2, factory.Requests.Count);
        foreach (var request in factory.Requests)
        {
            using var payload = JsonDocument.Parse(request.Body!);
            // Only a positive budget is sent: a launch value is the default, and a request's 0 would mean no limit.
            Assert.Equal(nativeBudget, payload.RootElement.TryGetProperty("thinking_budget", out var sent) ? sent.GetInt32() : null);
            Assert.Equal(thinkingEnabled, payload.RootElement.GetProperty("chat_template_kwargs")
                .GetProperty("enable_thinking").GetBoolean());
            Assert.False(payload.RootElement.TryGetProperty("thinking_token_budget", out _));
            Assert.False(payload.RootElement.TryGetProperty("thinking_budget_tokens", out _));
        }
    }

    // TensorFold reports a reply that ended (EOS) without closing its think block, or
    // with nothing after it, as a valid stop with reasoning only. The adapter keeps the
    // reasoning and usage; RunWorker owns the empty-terminal failure and its persistence.
    [Fact]
    public async Task ReasoningOnlyStopIsAValidCompletedTurnWithReasoningAndUsage()
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Sse(
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}]}\n\n"
                + "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"long reasoning\"},\"finish_reason\":null}]}\n\n"
                + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":7,\"total_tokens\":17,\"prompt_tokens_details\":{\"cached_tokens\":8}},\"tensorfold\":{\"prefill_s\":0.1,\"decode_s\":0.2}}\n\n"
                + "data: [DONE]\n\n")));
        var adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider()
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };

        var turn = await adapter.TurnExecutor.ExecuteTurnAsync(provider,
            new([HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 16),
            TestContext.Current.CancellationToken);

        Assert.True(string.IsNullOrEmpty(turn.AssistantContent));
        Assert.Equal("long reasoning", turn.ReasoningContent);
        Assert.Empty(turn.ToolCalls);
        Assert.Equal(HarnessFinishReason.Completed, turn.FinishReason);
        Assert.Equal(new HarnessTurnUsage(10, 7, 8), turn.Usage);
    }

    [Fact]
    public async Task NativeTerminalLengthPreservesKnownUsageAndPartialAssistantOutput()
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Sse(
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"partial\"},\"finish_reason\":null}]}\n\n"
                + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"length\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":16,\"total_tokens\":26}}\n\n"
                + "data: [DONE]\n\n")));
        var adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider()
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };

        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
            adapter.TurnExecutor.ExecuteTurnAsync(provider,
                new([HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 16),
                TestContext.Current.CancellationToken));

        Assert.Equal("partial", failure.PartialTurn.Content);
        Assert.Equal(new HarnessTurnUsage(10, 16, null),
            ((IHarnessCompletionLimitFailure)failure).Usage);
    }

    [Theory]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":null}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}],\"tensorfold\":{\"prefill_s\":-1}}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}],\"tensorfold\":{\"decode_tps\":\"fast\"}}")]
    public async Task StreamingRejectsNonterminalUsageAndInvalidTelemetry(string frame)
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Sse("data: " + frame + "\n\ndata: [DONE]\n\n")));
        var adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider()
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };

        var error = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            adapter.TurnExecutor.ExecuteTurnAsync(provider,
                new([HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 16),
                TestContext.Current.CancellationToken));

        Assert.Contains("TensorFold", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DescriptorMakesWorkflowAndIndependentMediaCapabilitiesExplicit()
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) =>
            throw new InvalidOperationException("Descriptor validation must not use HTTP."));
        var adapter = CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var catalog = new ProviderAdapterCatalog([adapter]);

        foreach (var purpose in new[]
        {
            ProviderPurpose.Chat, ProviderPurpose.Compaction, ProviderPurpose.MemoryCurator,
            ProviderPurpose.SkillLearning, ProviderPurpose.Embedding, ProviderPurpose.Reranking
        })
            Assert.True(adapter.Descriptor.TypeSupports(purpose));
        foreach (var purpose in new[]
        {
            ProviderPurpose.SpeechToText, ProviderPurpose.TextToSpeech, ProviderPurpose.ImageGeneration
        })
            Assert.False(adapter.Descriptor.TypeSupports(purpose));
        Assert.True(adapter.TurnExecutor.SupportsImageToolResults);
        Assert.True(adapter.TurnExecutor.SupportsVideoToolResults);
        Assert.True(catalog.TryResolveCapability<IProviderEmbeddingCapability>(ProviderTypes.TensorFold, out _));
        Assert.True(catalog.TryResolveCapability<IProviderRerankingCapability>(ProviderTypes.TensorFold, out _));
        Assert.False(catalog.TryResolveCapability<IProviderNativeContinuationCapability>(ProviderTypes.TensorFold, out _));
        Assert.True(catalog.TryResolveCapability<IProviderFunctionSubmissionCapability>(ProviderTypes.TensorFold, out _));
        Assert.Equal(new[] { "baseUrl", "useFor", "embeddingModel", "rerankingModel", "thinkingKeyword", "thinkingOnValue", "thinkingOffValue", "thinkingTopLevel", "mediaLimitBytes",
                "embeddingQueryFormat", "embeddingDocumentFormat", "requestsAtOnce" },
            adapter.Descriptor.ConfigurationFields.Select(field => field.Key));
    }
}
