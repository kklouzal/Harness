using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderAdapterCatalogTests
{
    [Fact]
    public void Resolve_ReturnsStaticLlamaCppAdapter()
    {
        var contextService = new LlamaCppContextService(
            new StubHttpClientFactory(),
            new LlamaCppSettings(
                new Uri("http://legacy.invalid/"),
                "legacy-model",
                TimeSpan.FromSeconds(30)),
            new StaticRuntimeSettingsAccessor(4096));
        var adapter = new LlamaCppProviderAdapter(
            contextService,
            new ProviderStatusProbe(new StubHttpClientFactory()),
            new OpenAiChatTransport(new StubHttpClientFactory()));
        var catalog = new ProviderAdapterCatalog(adapter);

        Assert.Same(adapter, catalog.Resolve(ProviderTypes.LlamaCpp));
        Assert.Equal(ProviderTypes.LlamaCpp, adapter.ProviderType);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("")]
    [InlineData("LLAMA.CPP")]
    public void Resolve_FailsClosedForUnknownProviderType(string providerType)
    {
        var contextService = new LlamaCppContextService(
            new StubHttpClientFactory(),
            new LlamaCppSettings(
                new Uri("http://legacy.invalid/"),
                "legacy-model",
                TimeSpan.FromSeconds(30)),
            new StaticRuntimeSettingsAccessor(4096));
        var catalog = new ProviderAdapterCatalog(new LlamaCppProviderAdapter(
            contextService,
            new ProviderStatusProbe(new StubHttpClientFactory()),
            new OpenAiChatTransport(new StubHttpClientFactory())));

        Assert.Throws<UnsupportedProviderTypeException>(() => catalog.Resolve(providerType));
    }

    [Fact]
    public async Task LlamaCppAdapter_UsesSharedOpenAiChatTransportWithoutChangingRequestOrStreamSemantics()
    {
        HttpRequestMessage? observedRequest = null;
        string? observedBody = null;
        var factory = new RecordingHttpClientFactory(async request =>
        {
            observedRequest = request;
            observedBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"think\",\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":2,\"total_tokens\":9}}\n\n"
                    + "data: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });
        var adapter = new LlamaCppProviderAdapter(
            CreateContextService(),
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0);
        var contentDeltas = new List<string>();
        var reasoningDeltas = new List<string>();

        var turn = await adapter.CompleteChatAsync(
            provider,
            [new Dictionary<string, object?> { ["role"] = "user", ["content"] = "hello" }],
            123,
            "required",
            delta => { contentDeltas.Add(delta); return ValueTask.CompletedTask; },
            delta => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; },
            CancellationToken.None,
            _ => { });

        Assert.Equal(HttpMethod.Post, observedRequest!.Method);
        Assert.Equal("/prefix/v1/chat/completions", observedRequest.RequestUri!.AbsolutePath);
        Assert.Equal("application/json", observedRequest.Content!.Headers.ContentType!.MediaType);
        using var payload = JsonDocument.Parse(observedBody!);
        Assert.Equal("selected-model", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal(123, payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
        Assert.True(payload.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal("think", turn.ReasoningContent);
        Assert.Equal("answer", turn.Content);
        Assert.Equal(["think"], reasoningDeltas);
        Assert.Equal(["answer"], contentDeltas);
        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(7, 2, 9), turn.Usage);
    }

    private static LlamaCppContextService CreateContextService() => new(
        new StubHttpClientFactory(),
        new LlamaCppSettings(
            new Uri("http://legacy.invalid/"),
            "legacy-model",
            TimeSpan.FromSeconds(30)),
        new StaticRuntimeSettingsAccessor(4096));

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
}
