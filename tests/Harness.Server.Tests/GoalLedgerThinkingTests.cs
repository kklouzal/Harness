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
                checkedCounting = true;
                return Json(path.EndsWith("/apply-template", StringComparison.Ordinal)
                    ? "{\"prompt\":\"rendered\"}" : "{\"count\":100}");
            }
            if (path.EndsWith("/tokenize", StringComparison.Ordinal)) return Json("{\"tokens\":[1]}");
            Assert.EndsWith("/v1/chat/completions", path, StringComparison.Ordinal);
            Assert.Equal(thinking, payload.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            checkedCompletion = true;
            return Json("{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}]}");
        });
        var factory = new Factory(handler);
        var context = new OpenAiCompatibleContextService(factory);
        var probe = new ProviderStatusProbe(factory);
        var chat = new OpenAiChatTransport(factory);
        var embeddings = new OpenAiEmbeddingTransport(factory);
        var catalog = new ProviderAdapterCatalog([
            new LlamaCppProviderAdapter(context, probe, chat, embeddings),
            new VllmProviderAdapter(context, probe, chat, embeddings)]);
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Ledger", type,
            new Uri("http://ledger.invalid/"), "ledger-model", TimeSpan.FromSeconds(10), true, 0);
        var options = new HarnessTextCompletionOptions(thinking, PersistentGoalLedgerContract.JsonSchema);
        HarnessMessage[] messages = [HarnessMessage.Instruction("Maintain goals"), HarnessMessage.User("Continue")];
        await catalog.ResolveCapability<IProviderPromptMetricsCapability>(type)
            .CountPlainPromptTokensAsync(provider, messages, options, CancellationToken.None);
        await catalog.ResolveCapability<IProviderTextCompletionCapability>(type).CompleteNonStreamingAsync(
            provider, messages, 1024, 0, 16384, HarnessPromptCaching.PreferReuse, options, CancellationToken.None);
        Assert.True(checkedCounting);
        Assert.True(checkedCompletion);
    }

    [Fact]
    public void DefaultThinkingDoesNotOverrideProviderPolicy()
    {
        using var json = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Hello")], 100));
        Assert.False(json.RootElement.TryGetProperty("chat_template_kwargs", out _));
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
