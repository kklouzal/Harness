using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// A llama.cpp provider with Use for Reranking against a fake llama.cpp server that answers as <c>format_response_rerank</c>
/// does: results sorted by descending score and cut to <c>top_n</c>. Requests pass the production credential handler.
/// </summary>
public sealed class LlamaCppRerankingTests
{
    private static readonly Uri Base = new("http://reranker.invalid:18082/");

    [Fact]
    public async Task RerankPostsEveryDocumentAndMapsScoresBackToInputOrderByIndex()
    {
        // Sorted by descending score as llama.cpp sends them, so position and index differ for every document.
        var server = new FakeLlamaCpp(_ => Json("""
            {"model":"qwen3-reranker","object":"list","usage":{"prompt_tokens":42,"total_tokens":42},
             "results":[{"index":2,"relevance_score":0.93},{"index":0,"relevance_score":0.41},{"index":1,"relevance_score":0.0007}]}
            """));
        var scores = await server.Adapter.RerankAsync(Provider(), "Where is the cat?",
            ["The cat sleeps on the sofa.", "Stock prices fell.", "The cat is in the garden."], CancellationToken.None);

        Assert.Equal([0.41, 0.0007, 0.93], scores);
        var request = Assert.Single(server.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri(Base, "v1/rerank"), request.Uri);
        Assert.Equal("application/json", request.ContentType);
        var body = JsonNode.Parse(request.Body)!.AsObject();
        Assert.Equal(["model", "query", "documents", "top_n"], body.Select(property => property.Key));
        Assert.Equal("qwen3-reranker", body["model"]!.GetValue<string>());
        Assert.Equal("Where is the cat?", body["query"]!.GetValue<string>());
        Assert.Equal("""["The cat sleeps on the sofa.","Stock prices fell.","The cat is in the garden."]""", body["documents"]!.ToJsonString());
        // Every document is asked for, so the server's top_n cut removes nothing.
        Assert.Equal(3, body["top_n"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("""{"results":[{"index":1,"relevance_score":0.9},{"index":0,"relevance_score":0.1}]}""")] // one missing (top_n cut)
    [InlineData("""{"results":[{"index":0,"relevance_score":0.9},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")] // repeated
    [InlineData("""{"results":[{"index":3,"relevance_score":0.9},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")] // out of range
    [InlineData("""{"results":[{"index":-1,"relevance_score":0.9},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[{"index":2,"relevance_score":0.9},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[{"index":2.5,"relevance_score":0.9},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[{"index":"2","relevance_score":0.9},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[{"relevance_score":0.9},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[{"index":2},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[{"index":2,"relevance_score":"0.9"},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[{"index":2,"relevance_score":null},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[{"index":2,"relevance_score":1e400},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")] // not finite
    [InlineData("""{"results":[{"index":2,"relevance_score":-1e400},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":[[2,0.9],{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]}""")]
    [InlineData("""{"results":{"0":0.9}}""")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""[]""")]
    [InlineData("""{"results":[],"results":[]}""")] // duplicate property
    [InlineData("""{"results":[{"index":2,"relevance_score":0.9},{"index":0,"relevance_score":0.8},{"index":1,"relevance_score":0.1}]""")] // truncated
    public async Task AResultListThatDoesNotNameEveryIndexOnceWithAFiniteScoreIsAProtocolFailure(string response)
    {
        var server = new FakeLlamaCpp(_ => Json(response));
        await Assert.ThrowsAsync<ProviderProtocolException>(() =>
            server.Adapter.RerankAsync(Provider(), "query", ["a", "b", "c"], CancellationToken.None));
    }

    [Fact]
    public async Task NegativeAndLogitScoresAreKeptAsTheServerSentThem()
    {
        // Rerankers other than Qwen3's send unbounded logits; only finiteness is required.
        var server = new FakeLlamaCpp(_ => Json("""{"results":[{"index":1,"relevance_score":7.25},{"index":0,"relevance_score":-11.5}]}"""));
        Assert.Equal([-11.5, 7.25], await server.Adapter.RerankAsync(Provider(), "query", ["a", "b"], CancellationToken.None));
    }

    [Fact]
    public async Task AnOversizedResponseIsRefusedWhetherDeclaredOrStreamed()
    {
        var padding = new string(' ', LlamaCppRerankTransport.MaxResponseBytes);
        var valid = """{"results":[{"index":0,"relevance_score":0.5}]}""";
        var declared = new FakeLlamaCpp(_ =>
        {
            var response = Json(valid);
            response.Content.Headers.ContentLength = LlamaCppRerankTransport.MaxResponseBytes + 1;
            return response;
        });
        var error = await Assert.ThrowsAsync<ProviderProtocolException>(() =>
            declared.Adapter.RerankAsync(Provider(), "query", ["a"], CancellationToken.None));
        Assert.Contains("64 KiB", error.Message, StringComparison.Ordinal);
        var streamed = new FakeLlamaCpp(_ => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(new UnknownLengthStream(Encoding.UTF8.GetBytes(valid + padding))) });
        error = await Assert.ThrowsAsync<ProviderProtocolException>(() =>
            streamed.Adapter.RerankAsync(Provider(), "query", ["a"], CancellationToken.None));
        Assert.Contains("64 KiB", error.Message, StringComparison.Ordinal);
        // Just inside the bound is accepted.
        var inside = new FakeLlamaCpp(_ => Json(valid + padding[..(LlamaCppRerankTransport.MaxResponseBytes - valid.Length)]));
        Assert.Equal([0.5], await inside.Adapter.RerankAsync(Provider(), "query", ["a"], CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotImplemented)] // a server started without --reranking
    [InlineData(HttpStatusCode.ServiceUnavailable)] // still loading the model
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task AnHttpErrorIsUnavailableAndNamesOnlyTheStatus(HttpStatusCode status)
    {
        var server = new FakeLlamaCpp(_ => new HttpResponseMessage(status)
        { Content = new StringContent("""{"error":{"message":"secret-ish provider text"}}""") });
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            server.Adapter.RerankAsync(Provider(), "query", ["a"], CancellationToken.None));
        Assert.Equal($"Reranking provider returned HTTP {(int)status} ({status}).", error.Message);
    }

    [Fact]
    public async Task TheProviderTimeoutBoundsTheCallAndIsReportedAsUnavailable()
    {
        var server = new FakeLlamaCpp(_ => throw new InvalidOperationException("not reached")) { Hang = true };
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => server.Adapter.RerankAsync(
            Provider() with { RequestTimeout = TimeSpan.FromMilliseconds(100) }, "query", ["a"], CancellationToken.None));
        Assert.Equal("Reranking provider is unavailable.", error.Message);
        // The caller's own cancellation stays a cancellation.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            server.Adapter.RerankAsync(Provider(), "query", ["a"], cancelled.Token));
    }

    [Fact]
    public async Task InvalidInputIsRefusedBeforeAnyRequest()
    {
        var server = new FakeLlamaCpp(_ => throw new InvalidOperationException("not reached"));
        var provider = Provider();
        await Assert.ThrowsAsync<ArgumentException>(() => server.Adapter.RerankAsync(provider, " ", ["a"], default));
        await Assert.ThrowsAsync<ArgumentException>(() => server.Adapter.RerankAsync(provider, "q", [], default));
        await Assert.ThrowsAsync<ArgumentException>(() => server.Adapter.RerankAsync(provider, "q", ["a", " "], default));
        await Assert.ThrowsAsync<ArgumentException>(() => server.Adapter.RerankAsync(provider, "q", ["a\ud800"], default));
        await Assert.ThrowsAsync<ArgumentException>(() => server.Adapter.RerankAsync(provider, "q",
            Enumerable.Repeat("a", LlamaCppRerankTransport.MaxDocuments + 1).ToArray(), default));
        await Assert.ThrowsAsync<ArgumentException>(() => server.Adapter.RerankAsync(provider, "q",
            [new string('a', HarnessProviderLimits.MaxProviderRequestBytes)], default));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task TheModelCatalogIsTheServersModelListAndHealthItsHealthRoute()
    {
        var healthy = true;
        var server = new FakeLlamaCpp(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => Json("""{"object":"list","data":[{"id":"qwen3-reranker","object":"model","owned_by":"llamacpp","meta":{"n_ctx_train":40960}}]}"""),
            "/health" => healthy ? Json("""{"status":"ok"}""") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var model = Assert.Single(await server.Adapter.ListModelsAsync(Provider(), CancellationToken.None));
        Assert.Equal("qwen3-reranker", model.Id);
        Assert.Null(model.SupportedReasoningEfforts);
        Assert.Equal(ProviderHealthState.Reachable, (await server.Adapter.GetHealthAsync(Provider(), CancellationToken.None)).State);
        healthy = false;
        Assert.Equal(ProviderHealthState.Unavailable, (await server.Adapter.GetHealthAsync(Provider(), CancellationToken.None)).State);
        // No chat-template thinking probe (props, apply-template, tokenize) runs against a reranker.
        Assert.All(server.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Equal(["/v1/models", "/health", "/health"], server.Requests.Select(request => request.Uri.AbsolutePath));
    }

    [Fact]
    public void RerankingIsAUseForOfTheLlamaCppTypeAndExclusive()
    {
        var descriptor = LlamaCppProviderAdapter.PluginDescriptor;
        Assert.Contains("reranking", descriptor.SupportedPurposes);
        Assert.Contains("reranking", descriptor.CapabilityNames);
        Assert.True(descriptor.OffersUseFor);
        var field = Assert.Single(descriptor.ConfigurationFields, field => field.Projection == ProviderConfigurationProjection.UseFor);
        Assert.Equal(["conversations", "embeddings", "both", "reranking"], field.Options!.Select(option => option.Value));
        // Reranking serves only reranking; no other setting includes it.
        foreach (var purpose in Enum.GetValues<ProviderPurpose>())
        {
            Assert.Equal(purpose == ProviderPurpose.Reranking, descriptor.Supports(purpose, ProviderUseFor.Reranking));
            foreach (var useFor in new[] { ProviderUseFor.Conversations, ProviderUseFor.Embeddings, ProviderUseFor.Both })
                if (purpose == ProviderPurpose.Reranking) Assert.False(descriptor.Supports(purpose, useFor));
        }
        Assert.True(descriptor.Supports(ProviderPurpose.Chat, ProviderUseFor.Both));
        Assert.True(descriptor.Supports(ProviderPurpose.Embedding, ProviderUseFor.Both));
        using var reranking = JsonDocument.Parse("""{"baseUrl":"http://192.168.1.250:18082/","useFor":"reranking"}""");
        Assert.True(ProviderConfiguration.TryNormalize(descriptor, reranking.RootElement, out var normalized, out var error), error);
        Assert.Equal(ProviderUseFor.Reranking, normalized!.UseFor);
        // An update that does not choose keeps Reranking.
        using var unchosen = JsonDocument.Parse("""{"baseUrl":"http://192.168.1.250:18082/"}""");
        Assert.True(ProviderConfiguration.TryNormalize(descriptor, unchosen.RootElement, out normalized, out error, ProviderUseFor.Reranking), error);
        Assert.Equal(ProviderUseFor.Reranking, normalized!.UseFor);

        // vLLM does not rerank and does not offer the choice.
        var vllm = VllmProviderAdapter.PluginDescriptor;
        Assert.DoesNotContain("reranking", vllm.SupportedPurposes);
        Assert.Equal(["conversations", "embeddings", "both"], vllm.ConfigurationFields
            .Single(field => field.Projection == ProviderConfigurationProjection.UseFor).Options!.Select(option => option.Value));
        Assert.False(ProviderConfiguration.TryNormalize(vllm, reranking.RootElement, out _, out _));

        Assert.Contains(LlamaCppRerankTransport.HttpClientName, ProviderHttp.ClientNames);
        Assert.Equal(ProviderCapabilities.Reranking, ProviderPluginDescriptor.KnownCapabilities & ProviderCapabilities.Reranking);
        var catalog = new ProviderAdapterCatalog([new FakeLlamaCpp(_ => new HttpResponseMessage(HttpStatusCode.NotFound)).Adapter]);
        Assert.True(catalog.TryResolveCapability<IProviderRerankingCapability>(ProviderTypes.LlamaCpp, out _));
        // Advertised without the capability, or the capability without the flag, is refused at startup.
        var advertised = Assert.Throws<InvalidOperationException>(() => new ProviderAdapterCatalog(
            [new DescriptorOnlyPlugin(new("test-reranker", "Test", ProviderCapabilities.Reranking, []))]));
        Assert.Contains("capability 'Reranking' is advertised=True but implemented=False", advertised.Message, StringComparison.Ordinal);
        var undeclared = Assert.Throws<InvalidOperationException>(() => new ProviderAdapterCatalog([new UndeclaredReranker()]));
        Assert.Contains("capability 'Reranking' is advertised=False but implemented=True", undeclared.Message, StringComparison.Ordinal);
    }

    private static ProviderConfig Provider() => new(Guid.NewGuid(), null, "Reranker", ProviderTypes.LlamaCpp, Base,
        "qwen3-reranker", TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: $$"""{"baseUrl":"{{Base.AbsoluteUri}}","useFor":"reranking"}""");

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? ContentType, string Body);

    private sealed class FakeLlamaCpp : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        private readonly HttpMessageHandler _pipeline;

        internal FakeLlamaCpp(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _respond = respond;
            _pipeline = new ProviderCredentialHandler(NoProviderCredentials.Instance) { InnerHandler = this };
            Adapter = new LlamaCppProviderAdapter(new OpenAiCompatibleContextService(this), new ProviderStatusProbe(this),
                new OpenAiChatTransport(this), new OpenAiEmbeddingTransport(this), new LlamaCppRerankTransport(this));
        }

        internal LlamaCppProviderAdapter Adapter { get; }
        internal List<RecordedRequest> Requests { get; } = [];
        internal bool Hang { get; init; }

        public HttpClient CreateClient(string name)
        {
            Assert.Contains(name, ProviderHttp.ClientNames);
            if (name != OpenAiCompatibleContextService.HttpClientName) Assert.Equal(LlamaCppRerankTransport.HttpClientName, name);
            return new(_pipeline, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.Method, request.RequestUri!, request.Content?.Headers.ContentType?.MediaType,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (Hang) await Task.Delay(Timeout.Infinite, cancellationToken);
            return _respond(request);
        }
    }

    private sealed record DescriptorOnlyPlugin(ProviderPluginDescriptor Descriptor) : IProviderPlugin;

    private sealed class UndeclaredReranker : IProviderPlugin, IProviderRerankingCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new("test-undeclared-reranker", "Undeclared", ProviderCapabilities.None, []);
        public Task<IReadOnlyList<double>> RerankAsync(ProviderConfig provider, string query, IReadOnlyList<string> documents,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

/// <summary>Runs only with HARNESS_LIVE_RERANKER_URL (and optionally HARNESS_LIVE_RERANKER_MODEL) set: a real llama.cpp reranker.</summary>
public sealed class LiveRerankerFactAttribute : FactAttribute
{
    public LiveRerankerFactAttribute(
        [System.Runtime.CompilerServices.CallerFilePath] string sourceFilePath = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = 0)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HARNESS_LIVE_RERANKER_URL")))
            Skip = "Set HARNESS_LIVE_RERANKER_URL to a llama.cpp server started with --reranking to run.";
    }
}

public sealed class LlamaCppRerankerLiveTests
{
    [LiveRerankerFact]
    public async Task ALiveRerankerScoresTheRelevantDocumentHighestInInputOrder()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IProviderCredentialSource>(services, NoProviderCredentials.Instance);
        Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
        services.AddProviderHttpClients();
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var factory = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IHttpClientFactory>(provider);
        var adapter = new LlamaCppProviderAdapter(new OpenAiCompatibleContextService(factory), new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var config = new ProviderConfig(Guid.NewGuid(), null, "Live reranker", ProviderTypes.LlamaCpp,
            new Uri(Environment.GetEnvironmentVariable("HARNESS_LIVE_RERANKER_URL")!),
            Environment.GetEnvironmentVariable("HARNESS_LIVE_RERANKER_MODEL") ?? "qwen3-reranker", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: """{"useFor":"reranking"}""");
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(ProviderHealthState.Reachable, (await adapter.GetHealthAsync(config, token)).State);
        var models = await adapter.ListModelsAsync(config, token);
        string[] documents =
        [
            "The quarterly report shows revenue grew by eight percent.",
            "Mittens the cat likes to sleep on the warm windowsill in the afternoon.",
            "Paris is the capital of France.",
        ];
        var scores = await adapter.RerankAsync(config, "Where does the cat sleep?", documents, token);
        TestContext.Current.SendDiagnosticMessage(
            $"Live reranker models [{string.Join(", ", models.Select(model => model.Id))}]; scores [{string.Join(", ", scores.Select(score => score.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))}].");
        Assert.Equal(documents.Length, scores.Count);
        Assert.Equal(1, scores.Select((score, index) => (score, index)).MaxBy(item => item.score).index);
    }
}
