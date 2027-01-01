using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderThinkingWireTests
{
    [Theory]
    [InlineData("low", true)]
    [InlineData("medium", true)]
    [InlineData("xhigh", true)]
    [InlineData("none", false)]
    public void VllmTokenizationReceivesGenerationNormalizedTemplateControls(string effort, bool enabled)
    {
        HarnessMessage[] messages = [HarnessMessage.User("Synthetic parity task")];
        var control = ThinkingControl.ReasoningEffort(effort);
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 32, tools: [], thinkingControl: control, providerType: ProviderTypes.Vllm));
        using var counting = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
            "model", messages, "auto", [], control));
        Assert.Equal(effort, generation.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.False(counting.RootElement.TryGetProperty("reasoning_effort", out _));
        var kwargs = counting.RootElement.GetProperty("chat_template_kwargs");
        Assert.Equal(effort, kwargs.GetProperty("reasoning_effort").GetString());
        Assert.Equal(enabled, kwargs.GetProperty("enable_thinking").GetBoolean());
        Assert.True(JsonElement.DeepEquals(kwargs, generation.RootElement.GetProperty("chat_template_kwargs")));
        Assert.True(JsonElement.DeepEquals(generation.RootElement.GetProperty("messages"),
            counting.RootElement.GetProperty("messages")));
    }

    [Fact]
    public void ExplicitThinkingRequiresAResolvedControl()
    {
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Synthetic task")], 32, enableThinking: false));
        using var request = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Synthetic task")], 32, enableThinking: false,
            thinkingControl: ThinkingControl.Boolean("thinking", "fixture-contract")));
        Assert.False(request.RootElement.GetProperty("chat_template_kwargs").GetProperty("thinking").GetBoolean());
    }

    [Fact]
    public void ProviderDefaultDoesNotForceThinkingOn()
    {
        var profile = ProviderThinkingProfiles.Create(ThinkingControl.Boolean("enable_thinking", "fixture-contract"), [], "fixture");
        using var request = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", [HarnessMessage.User("Synthetic task")], false, 32, tools: [], thinkingProfile: profile));
        Assert.False(request.RootElement.TryGetProperty("chat_template_kwargs", out _));
        Assert.False(request.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Theory]
    [InlineData((int)ProviderReasoningReplayPolicy.Unknown, false, false)]
    [InlineData((int)ProviderReasoningReplayPolicy.Preserve, true, true)]
    [InlineData((int)ProviderReasoningReplayPolicy.CurrentUserTurn, false, true)]
    public void CountingAndGenerationShareSeparateModelSpecificReasoningReplay(
        int policyValue, bool earlier, bool toolTurn)
    {
        HarnessMessage[] messages =
        [
            HarnessMessage.User("Earlier task"),
            HarnessMessage.Assistant("Earlier answer", reasoningContent: "earlier analysis"),
            HarnessMessage.User("Current task"),
            HarnessMessage.Assistant(null, [new("call_1", "fixture_tool", "{}")], "tool analysis"),
            HarnessMessage.ToolResult("call_1", "synthetic receipt")
        ];
        var profile = ProviderThinkingProfile.Unknown with { ReasoningReplayField = "reasoning", ReplayPolicy = (ProviderReasoningReplayPolicy)policyValue };
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 32, tools: [], thinkingProfile: profile));
        using var counting = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
            "model", messages, "auto", [], thinkingProfile: profile));
        var wire = generation.RootElement.GetProperty("messages");
        Assert.True(JsonElement.DeepEquals(wire, counting.RootElement.GetProperty("messages")));
        Assert.Equal(earlier, wire[1].TryGetProperty("reasoning", out _));
        Assert.Equal(toolTurn, wire[3].TryGetProperty("reasoning", out _));
        Assert.Equal("Earlier answer", wire[1].GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Null, wire[3].GetProperty("content").ValueKind);
    }

    [Fact]
    public void TensorFoldZeroBudgetProducesTheSameOffPromptForCountingAndGeneration()
    {
        HarnessMessage[] messages = [HarnessMessage.User("Synthetic task")];
        var control = ThinkingControl.Boolean("enable_thinking", "fixture-contract");
        var profile = ProviderThinkingProfile.Unknown with { Toggle = control };
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, true, 32, tools: [], thinkingControl: control,
            thinkingTokenBudget: 0, thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: profile));
        using var counting = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 1, tools: [], thinkingControl: control,
            thinkingTokenBudget: 0, thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: profile));
        Assert.False(generation.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.True(JsonElement.DeepEquals(generation.RootElement.GetProperty("chat_template_kwargs"),
            counting.RootElement.GetProperty("chat_template_kwargs")));
    }
    [Fact]
    public void ExplicitBudgetControlIsNotOverwrittenByProviderDefault()
    {
        var control = new ThinkingControl("thinking_token_budget", JsonSerializer.SerializeToElement(0), IsTopLevel: true);
        using var request = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", [HarnessMessage.User("Synthetic task")], false, 32, tools: [],
            thinkingControl: control, thinkingTokenBudget: -1));
        Assert.Equal(0, request.RootElement.GetProperty("thinking_token_budget").GetInt32());
        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", [HarnessMessage.User("Synthetic task")], false, 32, tools: [],
            thinkingControl: control, thinkingTokenBudget: 12));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TensorFoldHardZeroRequiresAnAuthoritativeOffSwitch(bool knownAlwaysThinking)
    {
        var profile = knownAlwaysThinking
            ? ProviderThinkingFixtures.TensorFold("""{"reasoning_efforts":["low","medium","high"]}""")
            : ProviderThinkingProfile.Unknown;
        var control = knownAlwaysThinking ? profile.Select("low") : ThinkingControl.Unknown;
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", [HarnessMessage.User("Synthetic task")], false, 32, tools: [], thinkingControl: control,
            thinkingTokenBudget: 0, thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: profile));
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Synthetic task")], 32, thinkingControl: control,
            thinkingTokenBudget: 0, thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: profile));
    }

    [Fact]
    public void TensorFoldHardZeroRetainsIndependentOffSwitchForConfiguredEffortAlias()
    {
        var model = ProviderThinkingFixtures.TensorFold(ProviderThinkingFixtures.GradedCapabilities);
        var configured = new ThinkingControl("reasoning_effort", JsonSerializer.SerializeToElement("low"),
            JsonSerializer.SerializeToElement("none"), true, "configured");
        var profile = ProviderThinkingProfiles.Configured(configured, model);
        HarnessMessage[] messages = [HarnessMessage.User("Synthetic task")];
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", messages, 32, enableThinking: true, thinkingControl: profile.Toggle,
            thinkingTokenBudget: 0, thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: profile));
        using var counting = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", messages, 1, enableThinking: true, thinkingControl: profile.Toggle,
            thinkingTokenBudget: 0, thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: profile));
        Assert.False(generation.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.True(JsonElement.DeepEquals(generation.RootElement.GetProperty("chat_template_kwargs"),
            counting.RootElement.GetProperty("chat_template_kwargs")));
    }

    // The served template, here gpt-oss's Harmony template, is the provider's concern: it neither blocks
    // exact counting nor alters what Harness sends.
    [Fact]
    public async Task ServedTemplateDoesNotDecideVllmCountingCompatibility()
    {
        var genericCounts = 0;
        using var handler = new WireHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/models", StringComparison.Ordinal))
                return Json("{\"data\":[{\"id\":\"synthetic-harmony\",\"max_model_len\":8192}]}");
            if (request.RequestUri.AbsolutePath.EndsWith("/tokenizer_info", StringComparison.Ordinal))
                return Json(JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.GptOssTemplate }));
            if (request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                if (body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()
                    == "Synthetic task") genericCounts++;
                return Json("{\"count\":10,\"tokens\":[1,2,3],\"prompt\":\"stable native fixture\"}");
            }
            throw new InvalidOperationException("Unexpected fixture protocol request.");
        });
        var service = new OpenAiCompatibleContextService(new WireFactory(handler));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Synthetic", ProviderTypes.Vllm,
            new Uri("http://fixture.invalid/"), "synthetic-harmony", TimeSpan.FromSeconds(10), true, 0);
        var metadata = await service.GetVllmMetadataAsync(provider, TestContext.Current.CancellationToken);
        var orchestration = await service.GetVllmOrchestrationMetadataAsync(provider, TestContext.Current.CancellationToken);
        Assert.Equal("compatible", metadata.Compatibility.Status);
        Assert.Equal("compatible", orchestration.Compatibility.Status);
        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal(10, await service.CountVllmPromptTokensAsync(
            provider, [HarnessMessage.User("Synthetic task")], "auto", TestContext.Current.CancellationToken));
        Assert.Equal(10, await service.CountPlainVllmPromptTokensAsync(
            provider, [HarnessMessage.User("Synthetic task")], TestContext.Current.CancellationToken));
        Assert.Equal(2, genericCounts);
        // Grouped calls with visible commentary are sent as they are; how the template renders them is the provider's.
        var profile = await service.ResolveThinkingProfileAsync(provider, TestContext.Current.CancellationToken);
        HarnessToolCall[] calls = [new("call_1", "fixture_tool", "{}"), new("call_2", "fixture_tool", "{}")];
        using var request = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("synthetic-harmony",
            [HarnessMessage.User("Synthetic task"), HarnessMessage.Assistant("Visible commentary", calls, "analysis"),
                .. calls.Select(call => HarnessMessage.ToolResult(call.CallId, "Synthetic receipt"))],
            false, 32, tools: [], thinkingProfile: profile));
        var assistant = request.RootElement.GetProperty("messages")[1];
        Assert.Equal("Visible commentary", assistant.GetProperty("content").GetString());
        Assert.Equal(2, assistant.GetProperty("tool_calls").GetArrayLength());
    }

    [Fact]
    public void IncludedReasoningReferenceMustBePreparedBeforeWireSerialization()
    {
        var assistant = HarnessMessage.Assistant("Visible answer")
            .WithReasoningSource(new(Guid.NewGuid(), 3));
        HarnessMessage[] messages = [HarnessMessage.User("Synthetic task"), assistant];
        var profile = ProviderThinkingProfile.Unknown with
        { ReasoningReplayField = "reasoning_content", ReplayPolicy = ProviderReasoningReplayPolicy.Preserve };
        Assert.Throws<ProviderProtocolException>(() => OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 32, tools: [], thinkingProfile: profile));
        using var unavailable = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 32, tools: [], thinkingProfile: ProviderThinkingProfile.Unknown));
        Assert.False(unavailable.RootElement.GetProperty("messages")[1].TryGetProperty("reasoning_content", out _));
    }

    [Fact]
    public void KnownUnsupportedToolsRejectGenerationAndBothGenericCountingRequests()
    {
        var profile = ProviderThinkingProfile.Unknown with { SupportsTools = false };
        HarnessMessage[] messages = [HarnessMessage.User("Synthetic task")];
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 32, thinkingProfile: profile));
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(
            messages, thinkingProfile: profile));
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
            "model", messages, "auto", thinkingProfile: profile));
        using var plain = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", messages, 32, thinkingProfile: profile));
        Assert.False(plain.RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public void ToolThinkingAdmissionAcceptsActualOffAndRejectsOnForGenerationAndCounting()
    {
        var toggle = ThinkingControl.Boolean("thinking", "fixture");
        var profile = ProviderThinkingProfile.Unknown with
        { Toggle = toggle, SupportsReasoningWithTools = false };
        HarnessMessage[] messages = [HarnessMessage.User("Synthetic task")];
        var off = toggle with { OnValue = toggle.OffValue };
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 32, thinkingControl: toggle, thinkingProfile: profile));
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(
            messages, thinkingControl: toggle, thinkingProfile: profile));
        Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
            "model", messages, "auto", thinkingControl: toggle, thinkingProfile: profile));
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 32, thinkingControl: off, thinkingProfile: profile));
        using var counting = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(
            messages, thinkingControl: off, thinkingProfile: profile));
        Assert.True(JsonElement.DeepEquals(generation.RootElement.GetProperty("chat_template_kwargs"),
            counting.RootElement.GetProperty("chat_template_kwargs")));
    }

    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.TensorFold)]
    public async Task InvalidMeasurementBudgetFailsBeforeDiscoveryOrCounting(string providerType)
    {
        using var handler = new WireHandler(_ => throw new InvalidOperationException("No HTTP expected."));
        var factory = new WireFactory(handler);
        var context = new OpenAiCompatibleContextService(factory);
        var status = new ProviderStatusProbe(factory);
        var transport = new OpenAiChatTransport(factory);
        IProviderPromptMetricsCapability adapter = providerType switch
        {
            ProviderTypes.LlamaCpp => new LlamaCppProviderAdapter(context, status, transport, new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory)),
            ProviderTypes.Vllm => new VllmProviderAdapter(context, status, transport, new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory)),
            _ => new TensorFoldProviderAdapter(new(context, new(factory)), status, transport, new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory))
        };
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Synthetic", providerType,
            new Uri("http://fixture.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => adapter.CountPromptTokensAsync(provider,
            [HarnessMessage.User("Synthetic task")], HarnessToolChoice.Auto, [],
            new(ThinkingTokenBudget: -2), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => adapter.CountPlainPromptTokensAsync(provider,
            [HarnessMessage.User("Synthetic task")], new(null, ThinkingTokenBudget: -2), TestContext.Current.CancellationToken));
        HarnessTextCompletionOptions[] invalidOptions =
        [
            new(null, ThinkingTokenBudget: -2),
            new(null, RequestLane: (HarnessProviderRequestLane)99),
            new(null, JsonSchema: new(" ", JsonSerializer.SerializeToElement(new { type = "object" }))),
            new(null, JsonSchema: new("fixture", JsonSerializer.SerializeToElement(Array.Empty<object>())))
        ];
        foreach (var options in invalidOptions)
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => adapter.CountPlainPromptTokensAsync(provider,
                [HarnessMessage.User("Synthetic task")], options, TestContext.Current.CancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => ((IProviderTextCompletionCapability)adapter)
                .CompleteNonStreamingAsync(provider, [HarnessMessage.User("Synthetic task")],
                    32, null, 4096, HarnessPromptCaching.NoReuse, options, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task TensorFoldKnownUnsupportedSchemaRejectsCountingAndGenerationBeforeTaskRequests()
    {
        var probes = 0;
        using var handler = new WireHandler(async request =>
        {
            Assert.EndsWith("/v1/tokenize", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            // Discovery's own two: the server's statement, and whether its template keeps earlier reasoning.
            Assert.Equal(probes == 0 ? "Reply briefly." : "Go on.", body.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
            probes++;
            return Json("""
                {"harness_tokenizer_version":1,"model":"model","context_length":8192,"count":3,
                 "capabilities":{"structured_output":false}}
                """);
        });
        var factory = new WireFactory(handler);
        var discovery = new ThinkingControlDiscovery(factory);
        var context = new OpenAiCompatibleContextService(factory, discovery);
        var adapter = new TensorFoldProviderAdapter(new(context, discovery), new(factory), new(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Synthetic", ProviderTypes.TensorFold,
            new Uri("http://fixture.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0);
        var options = new HarnessTextCompletionOptions(null, JsonSchema: new("fixture",
            JsonSerializer.SerializeToElement(new { type = "object" })));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.CountPlainPromptTokensAsync(provider,
            [HarnessMessage.User("Synthetic task")], options, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.CompleteNonStreamingAsync(provider,
            [HarnessMessage.User("Synthetic task")], 32, null, 4096, HarnessPromptCaching.NoReuse,
            options, TestContext.Current.CancellationToken));
        Assert.Equal(2, probes);
    }

    [Fact]
    public void ToolFreeAutoRequestsOmitToolInputsAndRequiredNeedsAnAvailableTool()
    {
        HarnessMessage[] messages = [HarnessMessage.User("Synthetic task")];
        byte[][] requests =
        [
            OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, false, 32, tools: []),
            OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages, tools: []),
            OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("model", messages, "auto", [])
        ];
        foreach (var bytes in requests)
        {
            using var request = JsonDocument.Parse(bytes);
            Assert.False(request.RootElement.TryGetProperty("tools", out _));
            Assert.False(request.RootElement.TryGetProperty("tool_choice", out _));
        }
        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, false, 32, "required", []));
        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages, "required", []));
        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("model", messages, "required", []));
    }

    [Theory]
    [InlineData((int)VllmPromptPreparation.Unqualified)]
    [InlineData((int)VllmPromptPreparation.NativeK3)]
    public void ForcedVllmCountingRequiresQualifiedPreparation(int mode)
    {
        var profile = ProviderThinkingProfile.Unknown with { PromptPreparation = (VllmPromptPreparation)mode };
        Assert.Throws<ProviderContextDiagnosticException>(() => OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
            "model", [HarnessMessage.User("Synthetic task")], "required", thinkingProfile: profile));
        using var ordinary = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
            "model", [HarnessMessage.User("Synthetic task")], "auto", thinkingProfile: profile));
        Assert.False(ordinary.RootElement.TryGetProperty("tool_choice", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("kimi_k3")]
    public async Task UnqualifiedVllmSchemaAndNamedFunctionsFailBeforeTaskCounting(string? renderer)
    {
        using var handler = new WireHandler(_ => throw new InvalidOperationException("Task HTTP must not be sent."));
        var service = new OpenAiCompatibleContextService(new WireFactory(handler), ThinkingTestConfiguration.UnavailableMetadata());
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Synthetic", ProviderTypes.Vllm,
            new Uri("http://fixture.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0,
            ConfigurationJson: renderer is null ? "{}" : "{\"vllmRenderer\":\"kimi_k3\"}");
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => service.CountPlainVllmPromptTokensAsync(provider,
            [HarnessMessage.User("Synthetic task")], TestContext.Current.CancellationToken,
            jsonSchema: new("fixture", schema)));
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => service.CountPlainVllmPromptTokensAsync(provider,
            [HarnessMessage.User("Synthetic task")], TestContext.Current.CancellationToken,
            function: new("submit_fixture", "Submit the fixture.", schema)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QualifiedHfCountingPreservesPromptDefinitionsWithoutUnsupportedTokenizeFields(bool function)
    {
        string? captured = null;
        using var handler = new WireHandler(async request =>
        {
            Assert.EndsWith("/tokenize", request.RequestUri!.AbsolutePath);
            captured = await request.Content!.ReadAsStringAsync();
            return Json("{\"count\":3}");
        });
        var service = new OpenAiCompatibleContextService(new WireFactory(handler), ThinkingTestConfiguration.UnavailableMetadata());
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Synthetic", ProviderTypes.Vllm,
            new Uri("http://fixture.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0,
            ConfigurationJson: "{\"vllmRenderer\":\"hf\"}");
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var definition = function ? new HarnessFunctionDefinition("submit_fixture", "Submit the fixture.", schema) : null;
        var responseSchema = function ? null : new HarnessJsonSchema("fixture", schema);
        HarnessMessage[] messages = [HarnessMessage.User("Synthetic task")];
        Assert.Equal(3, await service.CountPlainVllmPromptTokensAsync(provider, messages,
            TestContext.Current.CancellationToken, function: definition, jsonSchema: responseSchema));
        using var counting = JsonDocument.Parse(captured!);
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", messages, 32, jsonSchema: responseSchema, function: definition));
        Assert.False(counting.RootElement.TryGetProperty("tool_choice", out _));
        Assert.False(counting.RootElement.TryGetProperty("parallel_tool_calls", out _));
        Assert.False(counting.RootElement.TryGetProperty("response_format", out _));
        Assert.False(counting.RootElement.TryGetProperty("chat_template_kwargs", out _));
        Assert.True(JsonElement.DeepEquals(generation.RootElement.GetProperty("messages"), counting.RootElement.GetProperty("messages")));
        if (function) Assert.True(JsonElement.DeepEquals(generation.RootElement.GetProperty("tools"), counting.RootElement.GetProperty("tools")));
        else Assert.True(generation.RootElement.TryGetProperty("response_format", out _));
    }

    private static HttpResponseMessage Json(string value) => new(System.Net.HttpStatusCode.OK)
    { Content = new StringContent(value, System.Text.Encoding.UTF8, "application/json") };

    private sealed class WireFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class WireHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
