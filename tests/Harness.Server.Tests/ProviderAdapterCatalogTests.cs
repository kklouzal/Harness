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
        var catalog = new ProviderAdapterCatalog(adapter, CreateVllmAdapter());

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
            new OpenAiChatTransport(new StubHttpClientFactory())), CreateVllmAdapter());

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

    [Fact]
    public void Resolve_ReturnsStaticVllmAdapter()
    {
        var llamaCpp = new LlamaCppProviderAdapter(
            CreateContextService(),
            new ProviderStatusProbe(new StubHttpClientFactory()),
            new OpenAiChatTransport(new StubHttpClientFactory()));
        var vllm = CreateVllmAdapter();
        var catalog = new ProviderAdapterCatalog(llamaCpp, vllm);

        Assert.Same(vllm, catalog.Resolve(ProviderTypes.Vllm));
        Assert.Equal(ProviderTypes.Vllm, vllm.ProviderType);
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
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":1,\"total_tokens\":8}}\n\n"
                    + "data: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });
        var adapter = new VllmProviderAdapter(
            CreateContextService(),
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "vLLM", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0);

        var turn = await adapter.CompleteChatAsync(
            provider,
            [new Dictionary<string, object?> { ["role"] = "user", ["content"] = "hello" }],
            123,
            "required",
            _ => ValueTask.CompletedTask,
            delta => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; },
            CancellationToken.None,
            _ => { });

        Assert.Equal("/prefix/v1/chat/completions", observedRequest!.RequestUri!.AbsolutePath);
        using var payload = JsonDocument.Parse(observedBody!);
        Assert.Equal("selected-model", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal(123, payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
        Assert.Equal("inspect state", turn.ReasoningContent);
        Assert.Equal(["inspect ", "state"], reasoningDeltas);
        Assert.Equal("answer", turn.Content);
        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(7, 1, 8), turn.Usage);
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
        var contextService = new LlamaCppContextService(
            factory,
            new LlamaCppSettings(new Uri("http://fallback.invalid/"), "fallback", TimeSpan.FromSeconds(30)),
            new StaticRuntimeSettingsAccessor(4096));
        var adapter = new VllmProviderAdapter(
            contextService, new ProviderStatusProbe(factory), new OpenAiChatTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Selected vLLM", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/selected/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0);
        IReadOnlyList<object> toolPair =
        [
            new Dictionary<string, object?> { ["role"] = "system", ["content"] = "" },
            new Dictionary<string, object?>
            {
                ["role"] = "assistant", ["content"] = null,
                ["tool_calls"] = new[]
                {
                    new { id = "call_1", type = "function",
                        function = new { name = "exec", arguments = "{\"command\":\"pwd\"}" } }
                }
            },
            new Dictionary<string, object?>
            {
                ["role"] = "tool", ["tool_call_id"] = "call_1", ["content"] = "/workspace"
            }
        ];

        Assert.Equal(17, await adapter.CountPromptTokensAsync(provider, toolPair, CancellationToken.None));
        var metadata = await adapter.GetMetadataAsync(provider, CancellationToken.None);

        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal("compatible", metadata.Compatibility.Status);
        Assert.Equal(
            ["/selected/tokenize", "/selected/v1/models", "/selected/tokenize"],
            requests.Select(request => request.Path));
        using var countPayload = JsonDocument.Parse(requests[0].Body!);
        Assert.Equal("selected-model", countPayload.RootElement.GetProperty("model").GetString());
        Assert.Equal(3, countPayload.RootElement.GetProperty("messages").GetArrayLength());
        Assert.Equal("auto", countPayload.RootElement.GetProperty("tool_choice").GetString());
        Assert.True(countPayload.RootElement.GetProperty("tools").GetArrayLength() > 0);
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
            new OpenAiChatTransport(factory));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "vLLM", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/prefix/"), "selected-model",
            TimeSpan.FromSeconds(30), true, 0);

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            adapter.CompleteChatAsync(
                provider,
                [new Dictionary<string, object?> { ["role"] = "user", ["content"] = "hello" }],
                123,
                "auto",
                _ => ValueTask.CompletedTask,
                _ => ValueTask.CompletedTask,
                CancellationToken.None,
                _ => { }));

        Assert.StartsWith("vLLM returned invalid JSON", exception.Message, StringComparison.Ordinal);
    }

    private static LlamaCppContextService CreateContextService() => new(
        new StubHttpClientFactory(),
        new LlamaCppSettings(
            new Uri("http://legacy.invalid/"),
            "legacy-model",
            TimeSpan.FromSeconds(30)),
        new StaticRuntimeSettingsAccessor(4096));

    private static VllmProviderAdapter CreateVllmAdapter() => new(
        CreateContextService(),
        new ProviderStatusProbe(new StubHttpClientFactory()),
        new OpenAiChatTransport(new StubHttpClientFactory()));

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
