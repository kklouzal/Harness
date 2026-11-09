using System.Net;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerThinkingTests
{
    [Theory]
    [InlineData(ProviderTypes.LlamaCpp, true)]
    [InlineData(ProviderTypes.LlamaCpp, false)]
    [InlineData(ProviderTypes.Vllm, true)]
    [InlineData(ProviderTypes.Vllm, false)]
    public async Task PromptCountingAndCompletionUseTheSameExplicitThinkingSetting(string type, bool thinking)
    {
        var checkedCounting = false;
        var checkedCompletion = false;
        JsonElement countedPayload = default;
        using var handler = new Handler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/v1/models", StringComparison.Ordinal))
                return Json("{\"data\":[{\"id\":\"ledger-model\",\"max_model_len\":32768}]}");
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            if (path.EndsWith("/apply-template", StringComparison.Ordinal)
                || type == ProviderTypes.Vllm && path.EndsWith("/tokenize", StringComparison.Ordinal))
            {
                Assert.Equal(thinking, payload.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
                Assert.Equal("submit_goal_delta", payload.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
                countedPayload = payload.RootElement.Clone();
                checkedCounting = true;
                return Json(path.EndsWith("/apply-template", StringComparison.Ordinal)
                    ? "{\"prompt\":\"rendered\"}" : "{\"count\":100}");
            }
            if (path.EndsWith("/tokenize", StringComparison.Ordinal)) return Json("{\"tokens\":[1]}");
            Assert.EndsWith("/v1/chat/completions", path, StringComparison.Ordinal);
            Assert.Equal(thinking, payload.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            if (type == ProviderTypes.Vllm)
                Assert.Equal(321, payload.RootElement.GetProperty("thinking_token_budget").GetInt32());
            else
                Assert.Equal(321, payload.RootElement.GetProperty("thinking_budget_tokens").GetInt32());
            Assert.Equal("submit_goal_delta", payload.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
            Assert.False(payload.RootElement.TryGetProperty("response_format", out _));
            foreach (var field in type == ProviderTypes.Vllm ? new[] { "messages", "tools", "chat_template_kwargs" }
                : new[] { "messages", "tools", "tool_choice", "parallel_tool_calls", "chat_template_kwargs" })
                Assert.True(JsonElement.DeepEquals(countedPayload.GetProperty(field), payload.RootElement.GetProperty(field)),
                    $"Prompt measurement and generation differ for {field}.");
            if (type == ProviderTypes.Vllm)
            {
                Assert.False(countedPayload.TryGetProperty("tool_choice", out _));
                Assert.False(countedPayload.TryGetProperty("parallel_tool_calls", out _));
                Assert.Equal("submit_goal_delta", payload.RootElement.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString());
                Assert.False(payload.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
            }
            checkedCompletion = true;
            return Json(JsonSerializer.Serialize(new { choices = new[] { new { index = 0, finish_reason = "tool_calls", message = new { role = "assistant", tool_calls = new[] { new { id = "goal-submission", type = "function", function = new { name = "submit_goal_delta", arguments = "{\"decision\":\"apply\",\"operations\":[]}" } } } } } } }));
        });
        var factory = new Factory(handler);
        var context = new OpenAiCompatibleContextService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var probe = new ProviderStatusProbe(factory);
        var chat = new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var embeddings = new OpenAiEmbeddingTransport(factory);
        var catalog = new ProviderAdapterCatalog([
            new LlamaCppProviderAdapter(context, probe, chat, embeddings, new LlamaCppRerankTransport(factory)),
            new VllmProviderAdapter(context, probe, chat, embeddings)]);
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Ledger", type,
            new Uri("http://ledger.invalid/"), "ledger-model", TimeSpan.FromSeconds(10), true, 0, ConfigurationJson: type == ProviderTypes.Vllm ? ThinkingTestConfiguration.QualifiedVllm() : ThinkingTestConfiguration.Boolean);
        var options = new HarnessTextCompletionOptions(thinking, Function: PersistentGoalLedgerContract.SubmissionFunction,
            ThinkingTokenBudget: 321);
        HarnessMessage[] messages = [HarnessMessage.Instruction("Maintain goals"), HarnessMessage.User("Continue")];
        await catalog.ResolveCapability<IProviderPromptMetricsCapability>(type)
            .CountPlainPromptTokensAsync(provider, messages, options, CancellationToken.None);
        await catalog.ResolveCapability<IProviderTextCompletionCapability>(type).CompleteNonStreamingAsync(
            provider, messages, 1024, 0, 16384, HarnessPromptCaching.PreferReuse, options, CancellationToken.None);
        Assert.True(checkedCounting);
        Assert.True(checkedCompletion);
    }

    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    public async Task HelperAndSubmissionShareExactCountedToolsAndPairedContinuation(string type)
    {
        JsonElement counted = default;
        using var handler = new Handler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            if (path.EndsWith("/apply-template", StringComparison.Ordinal)
                || type == ProviderTypes.Vllm && path.EndsWith("/tokenize", StringComparison.Ordinal))
            {
                counted = payload.RootElement.Clone();
                if (type == ProviderTypes.Vllm) Assert.False(counted.TryGetProperty("tool_choice", out _));
                else Assert.Equal("required", counted.GetProperty("tool_choice").GetString());
                Assert.Equal(2, counted.GetProperty("tools").GetArrayLength());
                return Json(path.EndsWith("/apply-template", StringComparison.Ordinal) ? "{\"prompt\":\"rendered\"}" : "{\"count\":100}");
            }
            if (path.EndsWith("/tokenize", StringComparison.Ordinal)) return Json("{\"tokens\":[1]}");
            Assert.EndsWith("/v1/chat/completions", path, StringComparison.Ordinal);
            foreach (var field in type == ProviderTypes.Vllm ? new[] { "messages", "tools", "chat_template_kwargs" }
                : new[] { "messages", "tools", "tool_choice", "parallel_tool_calls", "chat_template_kwargs" })
                Assert.True(JsonElement.DeepEquals(counted.GetProperty(field), payload.RootElement.GetProperty(field)));
            Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
            Assert.False(payload.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
            if (type == ProviderTypes.Vllm) Assert.False(counted.TryGetProperty("parallel_tool_calls", out _));
            return Json(JsonSerializer.Serialize(new
            {
                choices = new[] { new { index = 0, finish_reason = "tool_calls", message = new
                { role = "assistant", tool_calls = new[] { new { id = "next", type = "function", function = new
                { name = "submit_goal_delta", arguments = "{\"decision\":\"apply\",\"operations\":[]}" } } } } } },
                usage = new { prompt_tokens = 100, completion_tokens = 10, total_tokens = 110 }
            }));
        });
        var factory = new Factory(handler);
        var context = new OpenAiCompatibleContextService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var probe = new ProviderStatusProbe(factory);
        var chat = new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var embeddings = new OpenAiEmbeddingTransport(factory);
        var adapters = new ProviderAdapterCatalog([new LlamaCppProviderAdapter(context, probe, chat, embeddings, new LlamaCppRerankTransport(factory)),
            new VllmProviderAdapter(context, probe, chat, embeddings)]);
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Test", type, new Uri("http://private.invalid/"),
            "model", TimeSpan.FromSeconds(10), true, 0, ConfigurationJson: type == ProviderTypes.Vllm ? ThinkingTestConfiguration.QualifiedVllm() : ThinkingTestConfiguration.Boolean);
        var options = new HarnessTextCompletionOptions(false, Function: PersistentGoalLedgerContract.SubmissionFunction,
            AdditionalFunction: GoalProgressSummary.Function);
        IReadOnlyList<HarnessMessage> messages = [HarnessMessage.Instruction("private observation"), HarnessMessage.User("current task"),
            .. GoalLedgerObserver.CreateSummaryFeedback(
                new("call_0", GoalProgressSummary.Name, "{\"detailRefs\":[\"d2\"]}"), "{\"summary\":\"Validated; deployment pending.\"}")];
        await adapters.ResolveCapability<IProviderPromptMetricsCapability>(type).CountPlainPromptTokensAsync(provider, messages, options, TestContext.Current.CancellationToken);
        var result = await adapters.ResolveCapability<IProviderTextCompletionCapability>(type).CompleteNonStreamingAsync(provider,
            messages, 1024, 0, 16384, HarnessPromptCaching.PreferReuse, options, TestContext.Current.CancellationToken);
        Assert.Equal("submit_goal_delta", result.FunctionCall!.Name);
    }

    [Fact]
    public void DefaultThinkingDoesNotOverrideProviderPolicy()
    {
        using var json = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Hello")], 100));
        Assert.False(json.RootElement.TryGetProperty("chat_template_kwargs", out _));
    }

    [Fact]
    public void ThinkingTokenBudgetIsEmittedAsAnIndependentVllmRequestField()
    {
        using var json = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Hello")], 4096,
            enableThinking: true, thinkingTokenBudget: 2048,
            thinkingControl: ThinkingControl.Boolean("enable_thinking", "fixture-contract")));
        Assert.Equal(2048, json.RootElement.GetProperty("thinking_token_budget").GetInt32());
    }

    [Fact]
    public void ThinkingTokenBudgetRejectsValuesBelowUnlimitedSentinel()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Hello")], 100, thinkingTokenBudget: -2));
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    { Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
