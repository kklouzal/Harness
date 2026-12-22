using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class LlamaCppMediaViewTests(ITestOutputHelper output)
{
    private const string CountPath = "/prefix/v1/chat/completions/input_tokens";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Images and video are admitted only when the server states the modality and can count a prompt that holds it.
    [Theory]
    [InlineData("""{"vision":true,"video":true,"audio":true}""", 200, true, true)]
    [InlineData("""{"vision":true,"audio":false}""", 200, true, false)]
    [InlineData("""{"vision":true,"video":true}""", 404, false, false)]
    [InlineData("""{"vision":true,"video":true}""", 500, false, false)]
    [InlineData("""{"vision":false,"video":false}""", null, false, false)]
    [InlineData("""{"vision":"true"}""", null, false, false)]
    [InlineData("null", null, false, false)]
    public async Task MediaNeedsAnAdvertisedModalityAndTheChatTokenCounter(string modalities, int? counter, bool images, bool videos)
    {
        var paths = new List<string>();
        var adapter = Adapter(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/prefix/props") return Json("{\"modalities\":" + modalities + "}");
            Assert.Equal(CountPath, request.RequestUri.AbsolutePath);
            return counter == 200 ? Json("{\"input_tokens\":9}") : new((HttpStatusCode)counter!.Value);
        });

        var support = await adapter.TurnExecutor.GetModelSupportAsync(Provider(), Token);

        Assert.Equal((images, videos, false), (support.Images, support.Videos, support.Audio));
        var fromMetrics = await adapter.GetModelSupportAsync(Provider(), Token);
        Assert.Equal((images, videos, false), (fromMetrics.Images, fromMetrics.Videos, fromMetrics.Audio));
        Assert.Equal(counter is null ? ["/prefix/props"] : new[] { "/prefix/props", CountPath }, paths.Distinct());
    }

    // The counter check decides media only. Whatever it meets, what /props answered stays; no answer (0 is a timeout)
    // leaves the stated modality to the count made before generation.
    [Theory]
    [InlineData(401, false)]
    [InlineData(503, true)]
    [InlineData(0, true)]
    public async Task CounterCheckNeverDiscardsTheAnsweredProfile(int counter, bool images)
    {
        var adapter = Adapter(request => request.RequestUri!.AbsolutePath == "/prefix/props"
            ? Json("""{"modalities":{"vision":true},"chat_template_caps":{"reasoning_effort_levels":["low","high"]}}""")
            : counter == 0 ? throw new TaskCanceledException() : new((HttpStatusCode)counter));
        var support = await adapter.TurnExecutor.GetModelSupportAsync(Provider(), Token);
        Assert.Equal(images, support.Images);
        Assert.Equal(["low", "high"], support.ReasoningEfforts);
    }

    // Counting loads a sleeping server's model again, so discovery (which a catalog read runs) must not ask for it.
    [Fact]
    public async Task SleepingServerIsNotWokenByDiscovery()
    {
        var adapter = Adapter(request =>
        {
            Assert.Equal("/prefix/props", request.RequestUri!.AbsolutePath);
            return Json("""{"is_sleeping":true,"modalities":{"vision":true,"video":false}}""");
        });
        var support = await adapter.TurnExecutor.GetModelSupportAsync(Provider(), Token);
        Assert.True(support.Images);
        Assert.False(support.Videos);
    }

    [Fact]
    public async Task RefusedMetadataAdmitsNoMedia()
    {
        var support = await Adapter(_ => new(HttpStatusCode.NotFound)).TurnExecutor.GetModelSupportAsync(Provider(), Token);
        Assert.False(support.Images);
        Assert.False(support.Videos);
    }

    [Fact]
    public async Task MediaPromptIsCountedByTheServerFromTheGenerationProjection()
    {
        var bodies = new List<string>();
        var adapter = Adapter(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/props")
                return Json("""{"modalities":{"vision":true,"video":true},"chat_template_caps":{"reasoning_effort_levels":["low","high"]}}""");
            Assert.Equal(CountPath, request.RequestUri.AbsolutePath);
            bodies.Add(request.Content!.ReadAsStringAsync(Token).GetAwaiter().GetResult());
            return Json("{\"input_tokens\":1141}");
        });
        var provider = Provider();
        var messages = VllmImageViewTests.Messages();

        Assert.Equal(1141, await adapter.CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, HarnessToolCatalog.All,
            new(ReasoningEffort: "low"), Token));
        Assert.Equal(1141, await adapter.CountPlainPromptTokensAsync(provider, messages, Token));

        Assert.Equal(3, bodies.Count); // the capability check, then the two counts
        using var chat = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("selected", messages, true, 64));
        using var count = JsonDocument.Parse(bodies[1]);
        Assert.Equal("selected", count.RootElement.GetProperty("model").GetString());
        Assert.Equal("low", count.RootElement.GetProperty("reasoning_effort").GetString());
        foreach (var property in new[] { "messages", "tools", "tool_choice" })
            Assert.True(JsonElement.DeepEquals(chat.RootElement.GetProperty(property), count.RootElement.GetProperty(property)), property);
        using var plain = JsonDocument.Parse(bodies[2]);
        Assert.True(JsonElement.DeepEquals(chat.RootElement.GetProperty("messages"), plain.RootElement.GetProperty("messages")));
    }

    // llama.cpp answers undecodable media with HTTP 500. Taken for an outage, that would pause the run and repeat it.
    [Theory]
    [InlineData(500, false)]
    [InlineData(503, true)]
    public async Task UndecodableMediaIsARefusalNotAnOutage(int status, bool outage)
    {
        var counts = 0;
        var adapter = Adapter(request => request.RequestUri!.AbsolutePath == "/prefix/props"
            ? Json("""{"modalities":{"vision":true,"video":true}}""")
            : ++counts == 1 ? Json("{\"input_tokens\":9}") : new((HttpStatusCode)status));

        var exception = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => adapter.CountPromptTokensAsync(
            Provider(), VllmImageViewTests.Messages(), HarnessToolChoice.Auto, Token));

        Assert.Contains($"HTTP {status}", exception.Message);
        Assert.Equal(outage, ProviderTransientRetry.Classify(exception, providerDeadlineExpired: false) is not null);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"input_tokens\":-1}")]
    [InlineData("{\"input_tokens\":\"9\"}")]
    public async Task InvalidMediaCountFails(string answer)
    {
        var counts = 0;
        var adapter = Adapter(request => Json(request.RequestUri!.AbsolutePath == "/prefix/props"
            ? """{"modalities":{"vision":true}}""" : ++counts == 1 ? "{\"input_tokens\":9}" : answer));
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => adapter.CountPromptTokensAsync(
            Provider(), VllmImageViewTests.Messages(), HarnessToolChoice.Auto, Token));
    }

    // Harness's count against the prompt the server reports for the same turn. Generates one bounded reply per case.
    [Fact]
    public async Task LiveMediaCountEqualsTheGeneratedPrompt()
    {
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_LLAMACPP_MEDIA_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_LLAMACPP_MEDIA_MODEL");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_LLAMACPP_MEDIA_BASE_URL and _MODEL for a llama.cpp server with a vision model; _VIDEO names an MP4 to include.");
        var factory = new Factory(null);
        var provider = Provider() with { BaseUrl = new Uri(endpoint), Model = model };
        var discovery = new ThinkingControlDiscovery(factory);
        var context = new OpenAiCompatibleContextService(factory, discovery);
        var adapter = new LlamaCppProviderAdapter(context, new(factory), new(factory, discovery), new(factory), new(factory));
        var support = await adapter.TurnExecutor.GetModelSupportAsync(provider, Token);
        Assert.True(support.Images);
        var cases = new List<(string Name, List<HarnessMessage> Messages)> { ("image", VllmImageViewTests.Messages()) };
        if (Environment.GetEnvironmentVariable("HARNESS_TEST_LLAMACPP_MEDIA_VIDEO") is { Length: > 0 } video)
        {
            Assert.True(support.Videos);
            var messages = VllmImageViewTests.Messages();
            messages[2] = HarnessMessage.ToolResult("view", "visual receipt",
                video: new("data:video/mp4;base64," + Convert.ToBase64String(await File.ReadAllBytesAsync(video, Token))));
            cases.Add(("video", messages));
        }
        foreach (var (name, messages) in cases)
        {
            var effort = support.ReasoningEfforts?.FirstOrDefault(value => value != "off");
            var counted = await adapter.CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, HarnessToolCatalog.All,
                new(ReasoningEffort: effort), Token);
            var turn = await adapter.TurnExecutor.ExecuteTurnAsync(provider, new HarnessTurnRequest(messages, model,
                Tools: HarnessToolCatalog.All, MaxCompletionTokens: 2048, ReasoningEffort: effort), Token);
            output.WriteLine($"{name}: counted={counted} generated={turn.Usage.PromptTokens}");
            Assert.Equal(counted, turn.Usage.PromptTokens);
        }
    }

    private static LlamaCppProviderAdapter Adapter(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var factory = new Factory(respond);
        var discovery = new ThinkingControlDiscovery(factory);
        return new(new(factory, discovery), new(factory), new(factory, discovery), new(factory), new(factory));
    }

    private static ProviderConfig Provider() => new(Guid.NewGuid(), Guid.NewGuid(), "llama.cpp", ProviderTypes.LlamaCpp,
        new Uri("http://provider.invalid/prefix/"), "selected", TimeSpan.FromSeconds(120), true, 0);

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    { Content = new StringContent(content) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } } };

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage>? respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => respond is null ? new() : new(new Handler(respond));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
