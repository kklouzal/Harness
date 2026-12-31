using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class TensorFoldContextServiceTests
{
    [Theory]
    [InlineData(false, "tensorfold")]
    [InlineData(true, "tensorfold")]
    [InlineData(true, "providerone")]
    public async Task MetadataRequiresExactTokenizerSupportWithoutOptionalThinkingDiscovery(
        bool tokenizerInstalled, string backend)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath switch
            {
                "/prefix/v1/models" => TensorFoldTestHttpClientFactory.Json(
                    "{\"data\":[{\"id\":\"selected-model\",\"n_ctx_train\":262144}]}"),
                "/prefix/health" => TensorFoldTestHttpClientFactory.Json(
                    "{\"ok\":true,\"backend\":\"" + backend + "\",\"context_length\":8192}"),
                "/prefix/v1/tokenize" when tokenizerInstalled => TensorFoldTestHttpClientFactory.TokenCount(12),
                "/prefix/v1/tokenize" => new HttpResponseMessage(HttpStatusCode.NotFound),
                _ => throw new InvalidOperationException("Metadata must not run optional thinking discovery.")
            }));

        var metadata = await CreateService(factory).GetMetadataAsync(
            Provider(), TestContext.Current.CancellationToken);

        Assert.Equal("available", metadata.Capability.Status);
        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal(tokenizerInstalled ? "compatible" : "unavailable", metadata.Compatibility.Status);
        if (!tokenizerInstalled)
            Assert.Contains("/v1/tokenize", metadata.Compatibility.Detail, StringComparison.Ordinal);
        Assert.Equal(["/prefix/health", "/prefix/v1/models", "/prefix/v1/tokenize"],
            factory.Requests.Select(request => request.Path).Order());
        using var payload = JsonDocument.Parse(factory.Requests.Single(
            request => request.Path == "/prefix/v1/tokenize").Body!);
        Assert.False(payload.RootElement.TryGetProperty("reasoning_effort", out _));
        Assert.False(payload.RootElement.TryGetProperty("chat_template_kwargs", out _));
    }

    [Theory]
    [InlineData("{\"ok\":true,\"backend\":42,\"context_length\":8192}")]
    [InlineData("{\"ok\":true,\"backend\":\"another-server\",\"context_length\":8192}")]
    [InlineData("{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":\"8192\"}")]
    [InlineData("{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":0}")]
    [InlineData("{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":-1}")]
    [InlineData("{\"ok\":false,\"backend\":\"tensorfold\",\"context_length\":8192}")]
    [InlineData("[]")]
    public async Task OrchestrationRejectsMalformedRuntimeContextInsideProviderBoundary(string health)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Json(request.RequestUri!.AbsolutePath == "/prefix/health"
                ? health : "{\"data\":[{\"id\":\"selected-model\"}]}")));

        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory).GetOrchestrationMetadataAsync(Provider(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OrchestrationRejectsConfiguredModelAbsentFromNativeCatalog()
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Json("{\"data\":[{\"id\":\"another-model\"}]}")));

        var error = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory).GetOrchestrationMetadataAsync(Provider(), TestContext.Current.CancellationToken));

        Assert.Contains("configured model", error.Message, StringComparison.Ordinal);
        // The health read runs beside the catalog read; it does not change the outcome.
        Assert.Equal(["/prefix/health", "/prefix/v1/models"], factory.Requests.Select(request => request.Path).Order());
    }

    // The reads overlap, but the catalog's verdict keeps precedence: a missing model is reported as such even
    // when the health read fails too, as when the catalog was read first.
    [Fact]
    public async Task OrchestrationReportsTheAbsentModelEvenWhenHealthAlsoFails()
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/prefix/health"
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : TensorFoldTestHttpClientFactory.Json("{\"data\":[{\"id\":\"another-model\"}]}")));

        var error = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory).GetOrchestrationMetadataAsync(Provider(), TestContext.Current.CancellationToken));

        Assert.Equal("TensorFold configured model was absent from model metadata.", error.Message);
    }

    // Both metadata reads precede every exact count, so one waits for the other's round trip only if they overlap.
    [Fact]
    public async Task OrchestrationReadsTheCatalogAndHealthInOneRoundTrip()
    {
        var healthArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new TensorFoldTestHttpClientFactory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/health")
            {
                healthArrived.TrySetResult();
                return TensorFoldTestHttpClientFactory.Json("{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":8192}");
            }
            // The catalog answers only once the health read is in flight too.
            await healthArrived.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return TensorFoldTestHttpClientFactory.Json("{\"data\":[{\"id\":\"selected-model\"}]}");
        });

        var metadata = await CreateService(factory).GetOrchestrationMetadataAsync(Provider(), TestContext.Current.CancellationToken);

        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal("compatible", metadata.Compatibility.Status);
    }

    [Theory]
    [InlineData("count", "-1")]
    [InlineData("count", "\"12\"")]
    [InlineData("count", "1.5")]
    [InlineData("count", "2147483648")]
    [InlineData("model", "\"wrong-model\"")]
    [InlineData("model", "false")]
    [InlineData("context_length", "0")]
    [InlineData("context_length", "\"8192\"")]
    [InlineData("harness_tokenizer_version", "2")]
    [InlineData("harness_tokenizer_version", "\"1\"")]
    public async Task ExactCountingRejectsInvalidCountOrTokenizerIdentity(string field, string invalidJson)
    {
        var response = new Dictionary<string, object?>
        {
            ["count"] = 12,
            ["model"] = "selected-model",
            ["context_length"] = 8192,
            ["harness_tokenizer_version"] = 1
        };
        response[field] = JsonSerializer.Deserialize<JsonElement>(invalidJson);
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(response))));

        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory, ThinkingTestConfiguration.UnavailableMetadata()).CountPlainPromptTokensAsync(Provider(),
                [HarnessMessage.User("hello")], null, TestContext.Current.CancellationToken));
        Assert.Single(factory.Requests);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"count\":1}")]
    [InlineData("{\"count\":1,\"count\":2,\"model\":\"selected-model\",\"context_length\":8192,\"harness_tokenizer_version\":1}")]
    public async Task ExactCountingRejectsMissingAmbiguousOrNonObjectEnvelope(string json)
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Json(json)));

        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory, ThinkingTestConfiguration.UnavailableMetadata()).CountPlainPromptTokensAsync(Provider(),
                [HarnessMessage.User("hello")], null, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("{\"error\":{\"message\":\"response_format   enum\\nhas too many values\",\"type\":\"invalid_request_error\"}}", " Provider: response_format enum has too many values")]
    [InlineData("{\"error\":\"bad request\"}", " Provider: bad request")]
    [InlineData("\"Bad Request\"", "")]
    [InlineData("[{\"error\":\"bad request\"}]", "")]
    [InlineData("{\"error\":\"\\ud800\"}", "")]
    [InlineData("{\"error\":\"bad\\u0000request\"}", " Provider: bad\uFFFDrequest")]
    [InlineData("not json", "")]
    [InlineData("{\"detail\":\"x\"}", "")]
    public async Task TokenizeRejectionCarriesTheProvidersBoundedReason(string body, string expected)
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

        var exception = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory, ThinkingTestConfiguration.UnavailableMetadata()).CountPlainPromptTokensAsync(Provider(),
                [HarnessMessage.User("hello")], null, TestContext.Current.CancellationToken));
        Assert.Equal("TensorFold v1/tokenize failed (HTTP 400)." + expected, exception.Message);
        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task TokenizeRejectionReasonIsCut()
    {
        var body = JsonSerializer.Serialize(new { error = new { message = new string('é', 400) } });
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

        var exception = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory, ThinkingTestConfiguration.UnavailableMetadata()).CountPlainPromptTokensAsync(Provider(),
                [HarnessMessage.User("hello")], null, TestContext.Current.CancellationToken));
        Assert.EndsWith(" Provider: " + new string('é', 299) + "…", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TokenCountingEnforcesBoundedResponseSize()
    {
        var json = JsonSerializer.Serialize(new
        {
            count = 12,
            padding = new string('x',
            OpenAiCompatibleContextService.MaxTemplateResponseBytes)
        });
        var factory = new TensorFoldTestHttpClientFactory((_, _) =>
            Task.FromResult(TensorFoldTestHttpClientFactory.Json(json)));

        await Assert.ThrowsAsync<ProviderPromptMeasurementTooLargeException>(() =>
            CreateService(factory, ThinkingTestConfiguration.UnavailableMetadata()).CountPlainPromptTokensAsync(Provider(),
                [HarnessMessage.User("hello")], null, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RuntimeSystemRoleProbeUsesBoundedRenderedPromptAndRequiresMarkerOrder(bool validOrder)
    {
        var prompt = validOrder
            ? "HARNESS_TENSORFOLD_SYSTEM_BEGIN then HARNESS_TENSORFOLD_SYSTEM_LATE then HARNESS_TENSORFOLD_SYSTEM_AFTER_TOOLS"
            : "HARNESS_TENSORFOLD_SYSTEM_LATE then HARNESS_TENSORFOLD_SYSTEM_BEGIN then HARNESS_TENSORFOLD_SYSTEM_AFTER_TOOLS";
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new { prompt }))));

        var supported = await CreateService(factory).ProbeRuntimeSystemMessageAsync(
            Provider(), TestContext.Current.CancellationToken);

        Assert.Equal(validOrder, supported);
        var request = Assert.Single(factory.Requests);
        Assert.Equal("/prefix/v1/tokenize", request.Path);
        using var payload = JsonDocument.Parse(request.Body!);
        Assert.True(payload.RootElement.GetProperty("return_prompt").GetBoolean());
        Assert.Equal(8, payload.RootElement.GetProperty("messages").GetArrayLength());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"prompt\":null}")]
    [InlineData("{\"prompt\":42}")]
    [InlineData("{\"prompt\":{}}")]
    public async Task RuntimeSystemRoleProbeRejectsMalformedSuccessMetadata(string response)
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Json(response)));

        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory).ProbeRuntimeSystemMessageAsync(
                Provider(), TestContext.Current.CancellationToken));
        Assert.Single(factory.Requests);
    }

    // The runtime-system placement probe is an optional capability hint: a stalled
    // tokenizer fails it within the shared capability bound, not the request timeout.
    [Fact]
    public async Task RuntimeSystemRoleProbeIsBoundedByTheCapabilityProbeTimeout()
    {
        var factory = new TensorFoldTestHttpClientFactory(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("unreachable");
        });
        var provider = Provider() with { RequestTimeout = TimeSpan.FromSeconds(900) };
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(factory).ProbeRuntimeSystemMessageAsync(provider, TestContext.Current.CancellationToken));
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        Assert.InRange(elapsed, OpenAiCompatibleContextService.CapabilityTimeout - TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task MalformedRuntimeSystemRoleMetadataIsRetriedAndRecoveredSupportIsCached()
    {
        var requests = 0;
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Json(++requests == 1 ? "{}" : JsonSerializer.Serialize(new
            {
                prompt = "HARNESS_TENSORFOLD_SYSTEM_BEGIN then HARNESS_TENSORFOLD_SYSTEM_LATE then HARNESS_TENSORFOLD_SYSTEM_AFTER_TOOLS"
            }))));
        var capability = new ProbeCapability(CreateService(factory));
        var cache = new RuntimeContextStatusService();
        var provider = Provider();

        Assert.False(await cache.IsSupportedAsync(provider, capability, TestContext.Current.CancellationToken));
        Assert.True(await cache.IsSupportedAsync(provider, capability, TestContext.Current.CancellationToken));
        Assert.True(await cache.IsSupportedAsync(provider, capability, TestContext.Current.CancellationToken));
        Assert.Equal(2, capability.CallCount);
        Assert.Equal(2, factory.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task RuntimeSystemRoleProbeTreatsTemplateRejectionAsDefinitiveAndOutagesAsUnavailable(
        HttpStatusCode status, bool definitive)
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(new HttpResponseMessage(status)));
        var service = CreateService(factory);
        if (definitive)
            Assert.False(await service.ProbeRuntimeSystemMessageAsync(Provider(), TestContext.Current.CancellationToken));
        else
            await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
                service.ProbeRuntimeSystemMessageAsync(Provider(), TestContext.Current.CancellationToken));

        // A definitive answer is cached by identity; an outage is retried.
        var cache = new RuntimeContextStatusService();
        var capability = new ProbeCapability(service);
        var provider = Provider();
        Assert.False(await cache.IsSupportedAsync(provider, capability, TestContext.Current.CancellationToken));
        Assert.False(await cache.IsSupportedAsync(provider, capability, TestContext.Current.CancellationToken));
        Assert.Equal(definitive ? 1 : 2, capability.CallCount);
    }

    private sealed class ProbeCapability(TensorFoldContextService service) : IProviderRuntimeSystemMessageCapability
    {
        public int CallCount { get; private set; }

        public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken cancellationToken)
        {
            CallCount++;
            return service.ProbeRuntimeSystemMessageAsync(provider, cancellationToken);
        }
    }

    [Theory]
    [InlineData("health", """{"ok":true,"backend":"\uD800","context_length":8192}""")]
    [InlineData("models", """{"data":[{"id":"\uD800"}]}""")]
    [InlineData("count", """{"count":12,"model":"\uD800","context_length":8192,"harness_tokenizer_version":1}""")]
    [InlineData("prompt", """{"prompt":"\uD800"}""")]
    public async Task MalformedUnicodeRemainsContainedInsideProviderBoundary(string surface, string malformed)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) => Task.FromResult(
            TensorFoldTestHttpClientFactory.Json(request.RequestUri!.AbsolutePath switch
            {
                "/prefix/health" => surface == "health" ? malformed
                    : "{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":8192}",
                "/prefix/v1/models" => surface == "models" ? malformed
                    : "{\"data\":[{\"id\":\"selected-model\"}]}",
                "/prefix/v1/tokenize" => malformed,
                _ => throw new InvalidOperationException("Unexpected provider route.")
            })));
        var service = CreateService(factory, surface is "health" or "models"
            ? null : ThinkingTestConfiguration.UnavailableMetadata());
        Task InvokeAsync() => surface switch
        {
            "health" or "models" => service.GetOrchestrationMetadataAsync(
                Provider(), TestContext.Current.CancellationToken),
            "count" => service.CountPlainPromptTokensAsync(Provider(),
                [HarnessMessage.User("hello")], null, TestContext.Current.CancellationToken),
            _ => service.ProbeRuntimeSystemMessageAsync(Provider(), TestContext.Current.CancellationToken)
        };

        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(InvokeAsync);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeCountingPreservesImageAndVideoToolResultInput(bool video)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) =>
        {
            Assert.Equal("/prefix/v1/tokenize", request.RequestUri!.AbsolutePath);
            return Task.FromResult(TensorFoldTestHttpClientFactory.TokenCount(1123));
        });
        var messages = video ? VllmVideoViewTests.Messages(includeImage: false)
            : VllmImageViewTests.Messages();
        var provider = Provider() with { ConfigurationJson = ThinkingTestConfiguration.Boolean };

        Assert.Equal(1123, await CreateService(factory, ThinkingTestConfiguration.UnavailableMetadata()).CountPromptTokensAsync(provider,
            messages, HarnessToolChoice.Auto, HarnessToolCatalog.All,
            TestContext.Current.CancellationToken));

        using var payload = JsonDocument.Parse(Assert.Single(factory.Requests).Body!);
        Assert.Equal(video ? "video_url" : "image_url", payload.RootElement.GetProperty("messages")[4]
            .GetProperty("content")[1].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("http://provider.invalid/", "/")]
    [InlineData("http://provider.invalid/v1", "/")]
    [InlineData("http://provider.invalid/v1/", "/")]
    [InlineData("http://provider.invalid/prefix/", "/prefix/")]
    [InlineData("http://provider.invalid/prefix/v1/", "/prefix/")]
    public void RuntimeRootPreservesProxyPrefixAndRemovesOnlyVersionSuffix(string endpoint, string root)
    {
        Assert.Equal(root, TensorFoldEndpoint.Root(Provider(endpoint)).AbsolutePath);
    }

    [Theory]
    [InlineData("http://provider.invalid/prefix/", "/prefix/v1/tokenize")]
    [InlineData("http://provider.invalid/prefix/v1/", "/prefix/v1/tokenize")]
    public async Task ForegroundCountingUsesSelectedToolsAndVersionedNativeTokenizer(
        string endpoint, string path)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) =>
        {
            Assert.Equal(path, request.RequestUri!.AbsolutePath);
            return Task.FromResult(TensorFoldTestHttpClientFactory.TokenCount(300_004));
        });
        var service = CreateService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = Provider(endpoint) with { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"query":{"type":"string"}},"required":["query"],"additionalProperties":false}
            """);
        IReadOnlyList<HarnessToolDefinition> tools = [new("lookup", "Look up a record.", schema)];
        IReadOnlyList<HarnessMessage> messages =
        [
            HarnessMessage.Instruction("Use the supplied lookup tool."),
            HarnessMessage.User("Find the record.")
        ];

        var count = await service.CountPromptTokensAsync(
            provider, messages, HarnessToolChoice.Required, tools, TestContext.Current.CancellationToken);

        Assert.Equal(300_004, count);
        var request = Assert.Single(factory.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        using var payload = JsonDocument.Parse(request.Body!);
        Assert.Equal("selected-model", payload.RootElement.GetProperty("model").GetString());
        Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
        var tool = Assert.Single(payload.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("lookup", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(2, payload.RootElement.GetProperty("messages").GetArrayLength());
        Assert.False(payload.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(payload.RootElement.GetProperty("return_tokens").GetBoolean());
    }

    [Fact]
    public async Task PlainCountingKeepsOnlyPrivateFunctionSubmissionAndThinkingPolicy()
    {
        var factory = new TensorFoldTestHttpClientFactory((_, _) =>
            Task.FromResult(TensorFoldTestHttpClientFactory.TokenCount(73)));
        var service = CreateService(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = Provider() with { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        var function = new HarnessFunctionDefinition("submit_result", "Submit the result.",
            JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"value":{"type":"string"}},"required":["value"],"additionalProperties":false}
                """));

        var count = await service.CountPlainPromptTokensAsync(provider,
            [HarnessMessage.User("Return the bounded result.")],
            new(EnableThinking: false, Function: function), TestContext.Current.CancellationToken);

        Assert.Equal(73, count);
        var request = Assert.Single(factory.Requests);
        Assert.Equal("/prefix/v1/tokenize", request.Path);
        using var payload = JsonDocument.Parse(request.Body!);
        var tool = Assert.Single(payload.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("submit_result", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("submit_result", payload.RootElement.GetProperty("tool_choice")
            .GetProperty("function").GetProperty("name").GetString());
        Assert.False(payload.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.False(payload.RootElement.TryGetProperty("response_format", out _));
        Assert.False(payload.RootElement.GetProperty("return_tokens").GetBoolean());
    }

    internal static ProviderConfig Provider(string endpoint = "http://provider.invalid/prefix/v1/") =>
        new(Guid.NewGuid(), Guid.NewGuid(), "TensorFold", ProviderTypes.TensorFold,
            new Uri(endpoint), "selected-model", TimeSpan.FromSeconds(30), true, 0);

    internal static TensorFoldContextService CreateService(
        IHttpClientFactory factory, ThinkingControlDiscovery? discovery = null) =>
        new(new(factory, discovery), discovery ?? new(factory));
}

internal sealed class TensorFoldTestHttpClientFactory(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : IHttpClientFactory
{
    private readonly object requestLock = new();
    private readonly List<TensorFoldTestRequest> requests = [];
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> requestResponder = responder;

    internal IReadOnlyList<TensorFoldTestRequest> Requests
    {
        get { lock (requestLock) return requests.ToArray(); }
    }

    public HttpClient CreateClient(string name) => new(new Handler(this))
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    internal static HttpResponseMessage TokenCount(int count) => Json(JsonSerializer.Serialize(new
    {
        count,
        model = "selected-model",
        context_length = 8192,
        harness_tokenizer_version = 1
    }));

    internal static HttpResponseMessage Sse(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };

    private sealed class Handler(TensorFoldTestHttpClientFactory factory) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (factory.requestLock)
                factory.requests.Add(new(request.Method, request.RequestUri!.AbsolutePath, body));
            return await factory.requestResponder(request, cancellationToken);
        }
    }
}

internal sealed record TensorFoldTestRequest(HttpMethod Method, string Path, string? Body);
