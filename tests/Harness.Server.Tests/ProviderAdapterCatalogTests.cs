using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderAdapterCatalogTests
{
    [Fact]
    public void Resolve_ReturnsStaticLlamaCppAdapter()
    {
        var factory = new StubHttpClientFactory();
        var contextService = new OpenAiCompatibleContextService(factory);
        var adapter = new LlamaCppProviderAdapter(
            contextService,
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var catalog = new ProviderAdapterCatalog([adapter, CreateVllmAdapter()]);

        Assert.Same(adapter, catalog.ResolvePlugin(ProviderTypes.LlamaCpp));
        Assert.Equal(ProviderTypes.LlamaCpp, adapter.ProviderType);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("")]
    [InlineData("LLAMA.CPP")]
    public void Resolve_FailsClosedForUnknownProviderType(string providerType)
    {
        var factory = new StubHttpClientFactory();
        var contextService = new OpenAiCompatibleContextService(factory);
        var catalog = new ProviderAdapterCatalog([new LlamaCppProviderAdapter(
            contextService,
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory)), CreateVllmAdapter()]);

        Assert.Throws<UnsupportedProviderTypeException>(() => catalog.ResolvePlugin(providerType));
        Assert.False(catalog.TryResolveCapability<IProviderHealthCapability>(providerType, out _));
    }

    [Fact]
    public async Task LlamaCppAdapter_UsesSharedOpenAiChatTransportWithoutChangingRequestOrStreamSemantics()
    {
        HttpRequestMessage? observedRequest = null;
        string? observedBody = null;
        var providerProgress = new List<HarnessProviderProgress>();
        var factory = new RecordingHttpClientFactory(async request =>
        {
            observedRequest = request;
            observedBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}],\"prompt_progress\":{\"total\":7,\"cache\":2,\"processed\":4,\"time_ms\":10}}\n\n"
                    + "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"think\",\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":2,\"total_tokens\":9},\"timings\":{\"cache_n\":2,\"prompt_n\":5,\"prompt_ms\":15,\"prompt_per_second\":333.3,\"predicted_n\":2,\"predicted_ms\":20,\"predicted_per_second\":100}}\n\n"
                    + "data: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });
        var adapter = new LlamaCppProviderAdapter(
            CreateContextService(),
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);
        var contentDeltas = new List<string>();
        var reasoningDeltas = new List<string>();

        var turn = await adapter.CompleteChatAsync(provider, new HarnessTurnRequest(
            [HarnessMessage.User("hello")], provider.Model,
            MaxCompletionTokens: 123,
            ToolChoice: HarnessToolChoice.Required, Tools: [ExecTool.ToolDefinition],
            ContentDeltaCallback: delta => { contentDeltas.Add(delta); return ValueTask.CompletedTask; },
            ReasoningDeltaCallback: delta => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; },
            ProviderProgressCallback: progress =>
            {
                providerProgress.Add(progress);
                return ValueTask.CompletedTask;
            },
            PromptCaching: HarnessPromptCaching.PreferReuse),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Post, observedRequest!.Method);
        Assert.Equal("/prefix/v1/chat/completions", observedRequest.RequestUri!.AbsolutePath);
        Assert.Equal("application/json", observedRequest.Content!.Headers.ContentType!.MediaType);
        using var payload = JsonDocument.Parse(observedBody!);
        Assert.Equal("selected-model", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal(123, payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
        Assert.True(payload.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("return_progress").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("cache_prompt").GetBoolean());
        Assert.Equal("think", turn.ReasoningContent);
        Assert.Equal("answer", turn.AssistantContent);
        Assert.Equal(["think"], reasoningDeltas);
        Assert.Equal(["answer"], contentDeltas);
        Assert.Equal(new HarnessTurnUsage(7, 2, 2), turn.Usage);
        Assert.Equal(4, Assert.Single(providerProgress).ProcessedInputTokens);
        Assert.Equal(15, turn.ProviderMetrics!.InputProcessingMilliseconds);
    }

    [Fact]
    public void Resolve_ReturnsStaticVllmAdapter()
    {
        var factory = new StubHttpClientFactory();
        var llamaCpp = new LlamaCppProviderAdapter(
            CreateContextService(),
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var vllm = CreateVllmAdapter();
        var catalog = new ProviderAdapterCatalog([llamaCpp, vllm]);

        Assert.Same(vllm, catalog.ResolvePlugin(ProviderTypes.Vllm));
        Assert.Equal(ProviderTypes.Vllm, vllm.ProviderType);
    }

    [Fact]
    public void Resolve_ReturnsIndependentTensorFoldAdapterAndRejectsTypeAliases()
    {
        var factory = new StubHttpClientFactory();
        var adapter = new TensorFoldProviderAdapter(
            new TensorFoldContextService(new(factory), new(factory)), new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var catalog = new ProviderAdapterCatalog([CreateVllmAdapter(), adapter]);

        Assert.Same(adapter, catalog.ResolvePlugin(ProviderTypes.TensorFold));
        Assert.Equal(ProviderTypes.TensorFold, adapter.Descriptor.Type);
        Assert.Equal("TensorFold", adapter.Descriptor.DisplayName);
        Assert.Throws<UnsupportedProviderTypeException>(() => catalog.ResolvePlugin("TensorFold"));
        Assert.False(catalog.TryResolveCapability<IProviderHealthCapability>("tensor-fold", out _));
    }

    [Fact]
    public async Task ProviderPluginEndpointPublishesRegisteredTensorFoldConfiguration()
    {
        await using var factory = new TestApplicationFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/provider-plugins");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var descriptor = Assert.Single(document.RootElement.EnumerateArray(),
            plugin => plugin.GetProperty("type").GetString() == ProviderTypes.TensorFold);
        Assert.Equal("TensorFold", descriptor.GetProperty("displayName").GetString());
        var baseUrl = Assert.Single(descriptor.GetProperty("configurationFields").EnumerateArray(),
            field => field.GetProperty("key").GetString() == "baseUrl");
        Assert.True(baseUrl.GetProperty("required").GetBoolean());
        Assert.Equal("httpUrl", baseUrl.GetProperty("kind").GetString());
        Assert.DoesNotContain(descriptor.GetProperty("configurationFields").EnumerateArray(),
            field => field.GetProperty("key").GetString() == "embeddingDimensions");
    }

    [Fact]
    public async Task VllmAdapter_UsesSharedOpenAiChatTransportWithoutChangingRequestOrStreamSemantics()
    {
        HttpRequestMessage? observedRequest = null;
        string? observedBody = null;
        var reasoningDeltas = new List<string>();
        var factory = new RecordingHttpClientFactory(async request =>
        {
            observedRequest = request;
            observedBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"id\":\"chatcmpl-vllm\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning\":\"inspect \"},\"finish_reason\":null}]}\n\n"
                    + "data: {\"id\":\"chatcmpl-vllm\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning\":\"state\",\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":1,\"total_tokens\":8,\"prompt_tokens_details\":{\"cached_tokens\":4,\"created_cache_tokens\":3}},\"metrics\":{\"time_to_first_token_ms\":85.2,\"generation_time_ms\":20,\"queue_time_ms\":5,\"mean_itl_ms\":null,\"tokens_per_second\":10.5}}\n\n"
                    + "data: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });
        var adapter = new VllmProviderAdapter(
            CreateContextService(),
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "vLLM", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

        var turn = await adapter.CompleteChatAsync(provider, new HarnessTurnRequest(
            [HarnessMessage.User("hello")], provider.Model,
            MaxCompletionTokens: 123,
            ToolChoice: HarnessToolChoice.Required, Tools: [ExecTool.ToolDefinition],
            ContentDeltaCallback: _ => ValueTask.CompletedTask,
            ReasoningDeltaCallback: delta => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; },
            PromptCaching: HarnessPromptCaching.PreferReuse),
            CancellationToken.None);

        Assert.Equal("/prefix/v1/chat/completions", observedRequest!.RequestUri!.AbsolutePath);
        using var payload = JsonDocument.Parse(observedBody!);
        Assert.Equal("selected-model", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal(123, payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
        Assert.False(payload.RootElement.TryGetProperty("return_progress", out _));
        Assert.False(payload.RootElement.TryGetProperty("cache_prompt", out _));
        Assert.False(payload.RootElement.TryGetProperty("id_slot", out _));
        Assert.Equal("inspect state", turn.ReasoningContent);
        Assert.Equal(["inspect ", "state"], reasoningDeltas);
        Assert.Equal("answer", turn.AssistantContent);
        Assert.Equal(new HarnessTurnUsage(7, 1, 4, 3), turn.Usage);
        Assert.Equal(85.2, turn.ProviderMetrics!.TimeToFirstTokenMilliseconds);
    }

    [Fact]
    public async Task VllmAdapter_ToolPairOrchestrationUsesSelectedProviderCountingAndMetadata()
    {
        var requests = new List<(string Path, string? Body)>();
        var factory = new AnyNamedRecordingHttpClientFactory(async request =>
        {
            requests.Add((request.RequestUri!.AbsolutePath,
                request.Content is null ? null : await request.Content.ReadAsStringAsync()));
            return request.RequestUri.AbsolutePath switch
            {
                "/selected/v1/models" => Json(
                    "{\"data\":[{\"id\":\"selected-model\",\"max_model_len\":8192}]}"),
                "/selected/tokenize" => Json("{\"count\":17}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });
        var contextService = new OpenAiCompatibleContextService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var adapter = new VllmProviderAdapter(
            contextService, new ProviderStatusProbe(factory), new OpenAiChatTransport(factory),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Selected vLLM", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/selected/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);
        IReadOnlyList<HarnessMessage> toolPair =
        [
            HarnessMessage.Instruction(""),
            HarnessMessage.Assistant(null,
            [
                new HarnessToolCall(
                    "call_1",
                    "exec",
                    JsonSerializer.Serialize(new { command = "pwd" }))
            ]),
            HarnessMessage.ToolResult("call_1", "/workspace")
        ];

        Assert.Equal(17, await adapter.CountPromptTokensAsync(provider, toolPair, CancellationToken.None));
        var metadata = await adapter.GetOrchestrationMetadataAsync(
            provider, CancellationToken.None);

        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal("compatible", metadata.Compatibility.Status);
        Assert.Equal(
            ["/selected/tokenize", "/selected/v1/models"],
            requests.Select(request => request.Path));
        using var countPayload = JsonDocument.Parse(requests[0].Body!);
        Assert.Equal("selected-model", countPayload.RootElement.GetProperty("model").GetString());
        Assert.Equal(3, countPayload.RootElement.GetProperty("messages").GetArrayLength());
        Assert.False(countPayload.RootElement.TryGetProperty("tool_choice", out _));
        Assert.True(countPayload.RootElement.GetProperty("tools").GetArrayLength() > 0);
    }

    [Fact]
    public async Task LlamaCppAdapter_OrchestrationReusesTheMetadataCompatibilityResult()
    {
        var requests = new List<string>();
        var factory = new AnyNamedRecordingHttpClientFactory(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(request.RequestUri.AbsolutePath switch
            {
                "/selected/props" => Json("""
                    {"default_generation_settings":{"n_ctx":8192},"chat_template_caps":{
                      "supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}
                    """),
                "/selected/v1/models" => Json(
                    "{\"models\":[{\"name\":\"selected-model\",\"capabilities\":[\"completion\"]}]," +
                    "\"data\":[{\"id\":\"selected-model\",\"n_ctx\":8192}]}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });
        var contextService = new OpenAiCompatibleContextService(factory);
        var adapter = new LlamaCppProviderAdapter(
            contextService, new ProviderStatusProbe(factory), new OpenAiChatTransport(factory),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Selected llama.cpp", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/selected/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

        var metadata = await adapter.GetOrchestrationMetadataAsync(
            provider, CancellationToken.None);

        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal("compatible", metadata.Compatibility.Status);
        Assert.Equal(2, requests.Count);
        Assert.Equal(["/selected/props", "/selected/v1/models"], requests.Order());
    }

    [Theory]
    [InlineData(false, "reuse", true, true)]
    [InlineData(true, "reuse", false, false)]
    [InlineData(false, "no-reuse", true, false)]
    [InlineData(true, "no-reuse", false, false)]
    public async Task NonStreamingCompletionTranslatesNeutralCacheIntentWithoutCrossProviderFields(
        bool useVllm,
        string cacheIntent,
        bool expectCachePromptField,
        bool expectedCachePrompt)
    {
        string? observedBody = null;
        var factory = new RecordingHttpClientFactory(async request =>
        {
            observedBody = await request.Content!.ReadAsStringAsync();
            return Json("""
                {"choices":[{"index":0,"message":{"role":"assistant","content":"summary"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":2,"total_tokens":10}}
                """);
        });
        OpenAiCompatibleProviderAdapter adapter = useVllm
            ? new VllmProviderAdapter(
                CreateContextService(), new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory))
            : new LlamaCppProviderAdapter(
                CreateContextService(), new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), useVllm ? "vLLM" : "llama.cpp",
            useVllm ? ProviderTypes.Vllm : ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

        var completion = await adapter.CompleteNonStreamingAsync(
            provider,
            [HarnessMessage.Instruction("stable"), HarnessMessage.User("summarize")],
            128,
            0,
            4096,
            cacheIntent == "reuse" ? HarnessPromptCaching.PreferReuse : HarnessPromptCaching.NoReuse,
            CancellationToken.None);

        Assert.Equal("summary", completion.Content);
        using var payload = JsonDocument.Parse(observedBody!);
        Assert.Equal(expectCachePromptField,
            payload.RootElement.TryGetProperty("cache_prompt", out var cachePrompt));
        if (expectCachePromptField) Assert.Equal(expectedCachePrompt, cachePrompt.GetBoolean());
    }

    [Fact]
    public async Task LlamaCppAdapter_RoutesForegroundAndBackgroundRequestsToDedicatedSlots()
    {
        var requests = new List<(string Path, string? Body)>();
        var factory = new AnyNamedRecordingHttpClientFactory(async request =>
        {
            requests.Add((request.RequestUri!.AbsolutePath,
                request.Content is null ? null : await request.Content.ReadAsStringAsync()));
            return request.RequestUri.AbsolutePath switch
            {
                "/prefix/props" => Json("{\"total_slots\":2}"),
                "/prefix/v1/chat/completions" => Json("""
                    {"choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                    """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });
        var context = new OpenAiCompatibleContextService(factory);
        var adapter = new LlamaCppProviderAdapter(
            context, new ProviderStatusProbe(factory), new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory), new LlamaCppRequestSlotResolver(context));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "llama.cpp", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: ThinkingTestConfiguration.Boolean);

        foreach (var lane in new[]
                 {
                     HarnessProviderRequestLane.ForegroundConversation,
                     HarnessProviderRequestLane.BackgroundMaintenance
                 })
        {
            await adapter.CompleteNonStreamingAsync(
                provider, [HarnessMessage.User("request")], 16, 0, 4096,
                HarnessPromptCaching.PreferReuse,
                new HarnessTextCompletionOptions(EnableThinking: null, RequestLane: lane),
                CancellationToken.None);
        }

        Assert.Equal(1, requests.Count(request => request.Path == "/prefix/props"));
        var completions = requests
            .Where(request => request.Path == "/prefix/v1/chat/completions")
            .Select(request => JsonDocument.Parse(request.Body!))
            .ToArray();
        try
        {
            Assert.Equal(2, completions.Length);
            Assert.Equal(0, completions[0].RootElement.GetProperty("id_slot").GetInt32());
            Assert.Equal(1, completions[1].RootElement.GetProperty("id_slot").GetInt32());
            Assert.All(completions,
                payload => Assert.True(payload.RootElement.GetProperty("cache_prompt").GetBoolean()));
        }
        finally
        {
            foreach (var completion in completions) completion.Dispose();
        }
    }

    // Pinned to two slots, every further slot of a larger server would stay idle.
    [Theory]
    [InlineData(1, null, null)]
    [InlineData(2, 0, 1)]
    [InlineData(4, null, null)]
    public async Task LlamaCppPinsRequestsOnlyOnAServerWithTwoSlots(int slots, int? foreground, int? background)
    {
        var resolver = new LlamaCppRequestSlotResolver(new OpenAiCompatibleContextService(
            new AnyNamedRecordingHttpClientFactory(_ => Task.FromResult(Json($$"""{"total_slots":{{slots}}}""")))));
        var provider = new ProviderConfig(Guid.NewGuid(), null, "llama.cpp", ProviderTypes.LlamaCpp, new Uri("http://provider.invalid/"),
            "selected-model", TimeSpan.FromSeconds(30), true, 0);
        Assert.Equal(foreground, await resolver.ResolveSlotAsync(provider, HarnessProviderRequestLane.ForegroundConversation, CancellationToken.None));
        Assert.Equal(background, await resolver.ResolveSlotAsync(provider, HarnessProviderRequestLane.BackgroundMaintenance, CancellationToken.None));
    }

    [Fact]
    public async Task LlamaCppSlotDiscoveryAbandonedByItsWaiterIsNotReplayedAsAFailure()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var propsRequests = 0;
        var factory = new AnyNamedRecordingHttpClientFactory(async request =>
        {
            if (Interlocked.Increment(ref propsRequests) == 1)
            {
                await release.Task;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return Json("{\"total_slots\":2}");
        });
        var resolver = new LlamaCppRequestSlotResolver(new OpenAiCompatibleContextService(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "llama.cpp", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0);
        using (var abandoned = new CancellationTokenSource())
        {
            var first = resolver.ResolveSlotAsync(provider, HarnessProviderRequestLane.ForegroundConversation, abandoned.Token);
            abandoned.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
        // The shared discovery now fails with nobody waiting on it.
        release.SetResult();
        var entries = (System.Collections.IDictionary)typeof(LlamaCppRequestSlotResolver)
            .GetField("entries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(resolver)!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            object entry;
            lock (typeof(LlamaCppRequestSlotResolver).GetField("gate", System.Reflection.BindingFlags.Instance
                     | System.Reflection.BindingFlags.NonPublic)!.GetValue(resolver)!)
                entry = entries.Values.Cast<object>().Single();
            var lazy = (Lazy<Task<int>>)entry.GetType().GetProperty("Value")!.GetValue(entry)!;
            if (lazy.Value.IsFaulted) break;
            Assert.True(DateTime.UtcNow < deadline, "The abandoned discovery did not complete.");
            await Task.Delay(10);
        }

        Assert.Equal(0, await resolver.ResolveSlotAsync(
            provider, HarnessProviderRequestLane.ForegroundConversation, CancellationToken.None));
        Assert.Equal(2, propsRequests);
    }

    [Fact]
    public async Task LlamaCppAdapter_DoesNotEmitOutOfRangeSlotForSingleSlotServer()
    {
        string? observedBody = null;
        var factory = new AnyNamedRecordingHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/props")
                return Json("{\"total_slots\":1}");
            observedBody = await request.Content!.ReadAsStringAsync();
            return Json("""
                {"choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                """);
        });
        var context = new OpenAiCompatibleContextService(factory);
        var adapter = new LlamaCppProviderAdapter(
            context, new ProviderStatusProbe(factory), new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory), new LlamaCppRequestSlotResolver(context));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "llama.cpp", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: ThinkingTestConfiguration.Boolean);

        await adapter.CompleteNonStreamingAsync(
            provider, [HarnessMessage.User("request")], 16, 0, 4096,
            HarnessPromptCaching.PreferReuse,
            new HarnessTextCompletionOptions(EnableThinking: null,
                RequestLane: HarnessProviderRequestLane.BackgroundMaintenance),
            CancellationToken.None);

        using var payload = JsonDocument.Parse(observedBody!);
        Assert.False(payload.RootElement.TryGetProperty("id_slot", out _));
    }

    // The empty-terminal retry's seed reaches the wire beside each adapter's own request
    // options (llama.cpp's slot), and a turn without a seed sends none.
    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    public async Task TurnExecutorSendsAnExplicitSamplingSeedOnlyWhenRequested(string providerType)
    {
        var chatBodies = new List<string>();
        var factory = new AnyNamedRecordingHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/props") return Json("{\"total_slots\":2}");
            chatBodies.Add(await request.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":1,\"total_tokens\":9}}\n\n"
                    + "data: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        });
        var context = new OpenAiCompatibleContextService(factory);
        var transport = new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata());
        OpenAiCompatibleProviderAdapter adapter = providerType == ProviderTypes.LlamaCpp
            ? new LlamaCppProviderAdapter(context, new ProviderStatusProbe(factory), transport,
                new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory), new LlamaCppRequestSlotResolver(context))
            : new VllmProviderAdapter(context, new ProviderStatusProbe(factory), transport,
                new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), providerType, providerType,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

        Assert.True(adapter.TurnExecutor.SupportsSamplingSeed);
        foreach (var seed in new int?[] { 1234567, null })
        {
            await adapter.TurnExecutor.ExecuteTurnAsync(provider, new HarnessTurnRequest(
                [HarnessMessage.User("hello")], provider.Model, Tools: [], MaxCompletionTokens: 16,
                SamplingSeed: seed), TestContext.Current.CancellationToken);
        }

        Assert.Equal(2, chatBodies.Count);
        using var seeded = JsonDocument.Parse(chatBodies[0]);
        using var unseeded = JsonDocument.Parse(chatBodies[1]);
        Assert.Equal(1234567, seeded.RootElement.GetProperty("seed").GetInt32());
        Assert.False(unseeded.RootElement.TryGetProperty("seed", out _));
        if (providerType == ProviderTypes.LlamaCpp)
            Assert.Equal(0, seeded.RootElement.GetProperty("id_slot").GetInt32());
    }

    // TensorFold's string priority is not a llama.cpp field and would fail vLLM's
    // integer priority validation, so neither receives it on any lane or path.
    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    public async Task BackgroundLaneRequestsCarryNoTensorFoldPriority(string providerType)
    {
        var bodies = new List<string>();
        var factory = new AnyNamedRecordingHttpClientFactory(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/props") return Json("{\"total_slots\":2}");
            var body = await request.Content!.ReadAsStringAsync();
            bodies.Add(body);
            if (body.Contains("\"stream\":true", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n"
                        + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":1,\"total_tokens\":9}}\n\n"
                        + "data: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                };
            return Json("{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}],"
                + "\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}");
        });
        var context = new OpenAiCompatibleContextService(factory);
        var transport = new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata());
        OpenAiCompatibleProviderAdapter adapter = providerType == ProviderTypes.LlamaCpp
            ? new LlamaCppProviderAdapter(context, new ProviderStatusProbe(factory), transport,
                new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory), new LlamaCppRequestSlotResolver(context))
            : new VllmProviderAdapter(context, new ProviderStatusProbe(factory), transport,
                new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), providerType, providerType,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

        await adapter.TurnExecutor.ExecuteTurnAsync(provider, new HarnessTurnRequest(
            [HarnessMessage.User("hello")], provider.Model, Tools: [], MaxCompletionTokens: 16,
            RequestLane: HarnessProviderRequestLane.BackgroundMaintenance), TestContext.Current.CancellationToken);
        await adapter.CompleteNonStreamingAsync(provider, [HarnessMessage.User("hello")], 16, 0, 4096,
            HarnessPromptCaching.PreferReuse, TestContext.Current.CancellationToken);

        Assert.Equal(2, bodies.Count);
        Assert.All(bodies, body => Assert.False(JsonDocument.Parse(body).RootElement.TryGetProperty("priority", out _)));
    }

    // Every request option is a wire field on both chat request paths; none is dropped.
    [Fact]
    public void RequestOptionsAreEmittedByBothChatSerializers()
    {
        var options = new OpenAiCompatibleRequestOptions(CachePrompt: true, SlotId: 1, Seed: 1234567,
            BackgroundPriority: true);
        using var streaming = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", [HarnessMessage.User("Hello")], true, 32, requestOptions: options));
        using var plain = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Hello")], 32, requestOptions: options));

        foreach (var payload in new[] { streaming.RootElement, plain.RootElement })
        {
            Assert.True(payload.GetProperty("cache_prompt").GetBoolean());
            Assert.Equal(1, payload.GetProperty("id_slot").GetInt32());
            Assert.Equal(1234567, payload.GetProperty("seed").GetInt32());
            Assert.Equal("background", payload.GetProperty("priority").GetString());
        }
    }

    [Fact]
    public async Task VllmAdapter_LabelsSharedStreamProtocolFailuresAsVllm()
    {
        var factory = new RecordingHttpClientFactory(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: nope\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        }));
        var adapter = new VllmProviderAdapter(
            CreateContextService(),
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()),
            new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "vLLM", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            adapter.CompleteChatAsync(provider, new HarnessTurnRequest(
                [HarnessMessage.User("hello")], provider.Model,
                MaxCompletionTokens: 123,
                ContentDeltaCallback: _ => ValueTask.CompletedTask,
                ReasoningDeltaCallback: _ => ValueTask.CompletedTask),
                CancellationToken.None));

        Assert.StartsWith("vLLM returned invalid JSON", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VllmAdapter_ReportsAStartedToolCallOnceEvenWhenItsArgumentStreamFails(bool malformed)
    {
        var started = new List<HarnessToolCallStart>();
        var factory = new RecordingHttpClientFactory(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call-1\",\"type\":\"function\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{\"}}]},\"finish_reason\":null}]}\n\n"
                + (malformed ? "data: nope\n\n" :
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n"),
                Encoding.UTF8, "text/event-stream")
        }));
        var adapter = new VllmProviderAdapter(CreateContextService(), new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "vLLM", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/"), "model", TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);
        Task<HarnessTurnResult> ExecuteAsync() => adapter.CompleteChatAsync(provider,
            new HarnessTurnRequest([HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 128,
                ToolCallStartedCallback: call =>
                {
                    started.Add(call);
                    return ValueTask.CompletedTask;
                }), CancellationToken.None);

        if (malformed)
            await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(ExecuteAsync);
        else
            Assert.Single((await ExecuteAsync()).ToolCalls);
        Assert.Equal(new HarnessToolCallStart("call-1", "lookup"), Assert.Single(started));
    }

    private static OpenAiCompatibleContextService CreateContextService() =>
        new(new StubHttpClientFactory());

    private static VllmProviderAdapter CreateVllmAdapter()
    {
        var factory = new StubHttpClientFactory();
        return new(CreateContextService(), new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
        }
    };

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException("Provider calls are not expected in catalog resolution tests.");
    }

    private sealed class RecordingHttpClientFactory(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(OpenAiChatTransport.HttpClientName, name);
            return new HttpClient(new RecordingHandler(responder)) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => responder(request);
    }

    private sealed class AnyNamedRecordingHttpClientFactory(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new RecordingHandler(responder)) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
