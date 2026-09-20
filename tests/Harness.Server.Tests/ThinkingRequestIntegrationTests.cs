using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ThinkingRequestIntegrationTests
{
    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.LlamaCpp)]
    public async Task SelectedReasoningEffortIsIdenticalForCountingAndGeneration(string type)
    {
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Test", type,
            new Uri("http://provider.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0);
        var requests = new List<(string Path, JsonElement Body)>();
        using var handler = new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            requests.Add((request.RequestUri!.AbsolutePath, body));
            return request.RequestUri.AbsolutePath switch
            {
                "/apply-template" => Json("{\"prompt\":\"rendered\"}"),
                "/tokenize" => Json("{\"count\":2,\"tokens\":[1,2]}"),
                _ => new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                }
            };
        });
        var factory = new Factory(handler);
        var discovery = new ThinkingControlDiscovery(factory);
        var context = new OpenAiCompatibleContextService(factory, discovery);
        var transport = new OpenAiChatTransport(factory, discovery);
        OpenAiCompatibleProviderAdapter adapter = type == ProviderTypes.Vllm
            ? new VllmProviderAdapter(context, new(factory), transport, new(factory))
            : new LlamaCppProviderAdapter(context, new(factory), transport, new(factory));
        HarnessMessage[] messages = [HarnessMessage.User("Continue")];
        var options = new HarnessPromptMeasurementOptions("high");

        await adapter.CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, [], options,
            CancellationToken.None);
        await adapter.CompleteChatAsync(provider, new(messages, provider.Model, Tools: [],
            MaxCompletionTokens: 100, ReasoningEffort: "high"), CancellationToken.None);

        var measured = requests.Single(item => type == ProviderTypes.Vllm
            ? item.Path == "/tokenize" : item.Path == "/apply-template").Body;
        var generated = requests.Single(item => item.Path == "/v1/chat/completions").Body;
        Assert.Equal("high", measured.GetProperty("reasoning_effort").GetString());
        Assert.Equal("high", generated.GetProperty("reasoning_effort").GetString());
        Assert.False(measured.TryGetProperty("chat_template_kwargs", out _));
        Assert.False(generated.TryGetProperty("chat_template_kwargs", out _));
    }

    [Theory]
    [InlineData(ProviderTypes.Vllm, "thinking", false)]
    [InlineData(ProviderTypes.LlamaCpp, "thinking", false)]
    [InlineData(ProviderTypes.Vllm, "reasoning_effort", true)]
    [InlineData(ProviderTypes.LlamaCpp, "reasoning_effort", true)]
    public async Task CountingAndGenerationHonorConfiguredValuesForMainAndHiddenWork(string type, string keyword, bool topLevel)
    {
        var configuration = JsonSerializer.Serialize(new
        {
            thinkingKeyword = keyword,
            thinkingOnValue = topLevel ? "\"high\"" : "true",
            thinkingOffValue = topLevel ? "\"none\"" : "false",
            thinkingTopLevel = topLevel
        });
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Test", type,
            new Uri("http://provider.invalid/"), "model", TimeSpan.FromSeconds(10), true, 0,
            ConfigurationJson: configuration);
        var requests = new List<(string Path, JsonElement Body)>();
        using var handler = new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method); // Explicit overrides require no discovery traffic.
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, body));
            if (path == "/apply-template") return Json("{\"prompt\":\"rendered\"}");
            if (path == "/tokenize") return Json("{\"count\":2,\"tokens\":[1,2]}");
            Assert.Equal("/v1/chat/completions", path);
            return body.GetProperty("stream").GetBoolean()
                ? new(HttpStatusCode.OK) { Content = new StringContent("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") }
                : Json("{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Done\"},\"finish_reason\":\"stop\"}]}");
        });
        var factory = new Factory(handler);
        var discovery = new ThinkingControlDiscovery(factory);
        var context = new OpenAiCompatibleContextService(factory, discovery);
        var transport = new OpenAiChatTransport(factory, discovery);
        OpenAiCompatibleProviderAdapter adapter = type == ProviderTypes.Vllm
            ? new VllmProviderAdapter(context, new(factory), transport, new(factory))
            : new LlamaCppProviderAdapter(context, new(factory), transport, new(factory));
        HarnessMessage[] messages = [HarnessMessage.User("Continue")];
        await adapter.CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, [], CancellationToken.None);
        await adapter.CompleteChatAsync(provider, new(messages, provider.Model, Tools: [], MaxCompletionTokens: 100), CancellationToken.None);
        CheckRequests(enabled: true);
        requests.Clear();
        await new GoalLedgerTokenBudget(provider, adapter, 100, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
            .MeasureAsync("Ledger guidance", "Continue", CancellationToken.None);
        var ledgerMeasurements = requests.Where(item => type == ProviderTypes.Vllm
            ? item.Path == "/tokenize" : item.Path == "/apply-template").ToArray();
        Assert.Equal(2, ledgerMeasurements.Length);
        foreach (var measurement in ledgerMeasurements)
        {
            var value = (topLevel ? measurement.Body : measurement.Body.GetProperty("chat_template_kwargs")).GetProperty(keyword);
            if (topLevel) Assert.Equal("high", value.GetString());
            else Assert.True(value.GetBoolean());
        }
        requests.Clear();
        var options = new HarnessTextCompletionOptions(false);
        await adapter.CountPlainPromptTokensAsync(provider, messages, options, CancellationToken.None);
        await adapter.CompleteNonStreamingAsync(provider, messages, 100, null, 4096, HarnessPromptCaching.PreferReuse, options, CancellationToken.None);
        CheckRequests(enabled: false);

        void CheckRequests(bool enabled)
        {
            var measured = requests.Single(item => type == ProviderTypes.Vllm ? item.Path == "/tokenize" : item.Path == "/apply-template").Body;
            var generated = requests.Single(item => item.Path == "/v1/chat/completions").Body;
            var countedValue = (topLevel ? measured : measured.GetProperty("chat_template_kwargs")).GetProperty(keyword);
            var generatedValue = (topLevel ? generated : generated.GetProperty("chat_template_kwargs")).GetProperty(keyword);
            Assert.True(JsonElement.DeepEquals(countedValue, generatedValue));
            if (topLevel) Assert.Equal(enabled ? "high" : "none", generatedValue.GetString());
            else Assert.Equal(enabled, generatedValue.GetBoolean());
        }
    }

    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.LlamaCpp)]
    public void ProviderSettingsValidateAndPreserveOverride(string type)
    {
        var descriptor = type == ProviderTypes.Vllm ? VllmProviderAdapter.PluginDescriptor : LlamaCppProviderAdapter.PluginDescriptor;
        var valid = JsonSerializer.SerializeToElement(new
        {
            baseUrl = "http://provider.invalid/",
            thinkingKeyword = "thinking",
            thinkingOnValue = "true",
            thinkingOffValue = "false"
        });
        Assert.True(ProviderConfiguration.TryNormalize(descriptor, valid, out var normalized, out var error), error);
        using var saved = JsonDocument.Parse(normalized!.Json);
        Assert.Equal("thinking", saved.RootElement.GetProperty("thinkingKeyword").GetString());
        var invalid = JsonSerializer.SerializeToElement(new { baseUrl = "http://provider.invalid/", thinkingKeyword = "thinking" });
        Assert.False(ProviderConfiguration.TryNormalize(descriptor, invalid, out _, out error));
        Assert.Contains("on/off", error);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
