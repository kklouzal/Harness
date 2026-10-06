using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ThinkingControlDiscoveryTests
{
    [Theory]
    [InlineData("duplicate")]
    [InlineData("surrogate")]
    [InlineData("nul")]
    public async Task AmbiguousOrUnpersistableTemplateRenderingCannotAdvertiseAControl(string malformed)
    {
        var factory = new Factory(request =>
        {
            if (request.Method == HttpMethod.Get) return "{}";
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                && kwargs.TryGetProperty("enable_thinking", out var flag) && flag.ValueKind == JsonValueKind.True;
            var text = enabled ? "on" : "off";
            return malformed switch
            {
                "duplicate" => "{\"prompt\":\"ignored\",\"prompt\":\"" + text + "\"}",
                "surrogate" => "{\"prompt\":\"" + text + "\\ud800\"}",
                "nul" => "{\"prompt\":\"" + text + "\\u0000\"}",
                _ => throw new InvalidOperationException("Unknown fixture")
            };
        });
        var result = await new ThinkingControlDiscovery(factory).ResolveAsync(Provider("llama.cpp"), CancellationToken.None);
        Assert.Null(result.Keyword);
    }

    [Fact]
    public async Task InvalidOptionalTemplateHintDoesNotEscapeAsAnUnclassifiedDecoderFailure()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request => request.Method == HttpMethod.Get
            ? "{\"chat_template\":\"\\ud800\"}" : "{\"prompt\":\"unchanged\"}"));
        Assert.Null((await discovery.ResolveAsync(Provider("llama.cpp"), CancellationToken.None)).Keyword);
    }

    [Theory]
    [InlineData("vllm", "thinking")]
    [InlineData("llama.cpp", "enable_thinking")]
    [InlineData("tensorfold", "enable_thinking")]
    public async Task DiscoversBooleanControlAndCachesWithoutGeneration(string type, string keyword)
    {
        var count = 0;
        var factory = new Factory(request =>
        {
            count++;
            if (request.Method == HttpMethod.Get)
                return JsonSerializer.Serialize(new { chat_template = "{% if " + keyword + " %} reasoning {% endif %}" });
            Assert.DoesNotContain("completions", request.RequestUri!.AbsolutePath);
            Assert.NotNull(request.Content!.Headers.ContentLength);
            Assert.False(request.Headers.TransferEncodingChunked == true);
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.GetProperty("chat_template_kwargs").GetProperty(keyword).GetBoolean();
            return type is "vllm" or "tensorfold" ? JsonSerializer.Serialize(new { tokens = new[] { enabled ? 1 : 2 } })
                : JsonSerializer.Serialize(new { prompt = enabled ? "<think>" : "</think>" });
        });
        var discovery = new ThinkingControlDiscovery(factory);
        var provider = Provider(type);
        var result = await discovery.ResolveAsync(provider, CancellationToken.None);
        Assert.Equal(keyword, result.Keyword);
        Assert.Equal("template-probe", result.Source);
        Assert.Equal(result, await discovery.ResolveAsync(provider, CancellationToken.None));
        Assert.Equal(type == "tensorfold" ? 4 : 5, count);
    }

    [Fact]
    public async Task IgnoredKwargsRemainUnknownAndTokenCountsAreNotEnough()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request => request.Method == HttpMethod.Get
            ? "{\"chat_template\":\"enable_thinking\"}" : "{\"count\":42}"));
        Assert.Null((await discovery.ResolveAsync(Provider("vllm"), CancellationToken.None)).Keyword);
    }

    [Fact]
    public async Task NondeterministicRenderingDoesNotEstablishControl()
    {
        var calls = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request => request.Method == HttpMethod.Get
            ? "{\"chat_template\":\"enable_thinking\"}"
            : JsonSerializer.Serialize(new { tokens = new[] { ++calls } })));
        Assert.Null((await discovery.ResolveAsync(Provider("vllm"), CancellationToken.None)).Keyword);
    }

    [Fact]
    public async Task MalformedFirstCandidateDoesNotPreventSecondCandidateDiscovery()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get) return "{}";
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var kwargs = body.RootElement.GetProperty("chat_template_kwargs");
            if (kwargs.TryGetProperty("enable_thinking", out _)) return "invalid json";
            return JsonSerializer.Serialize(new { tokens = new[] { kwargs.GetProperty("thinking").GetBoolean() ? 1 : 2 } });
        }));
        Assert.Equal("thinking", (await discovery.ResolveAsync(Provider("vllm"), CancellationToken.None)).Keyword);
    }

    [Fact]
    public async Task ExplicitOverrideNeedsNoProviderRequestsAndPreservesOtherKwargs()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(_ => throw new Exception("No discovery expected")));
        var provider = Provider("vllm") with { ConfigurationJson = """{"thinkingKeyword":"reasoning_effort","thinkingOnValue":"\"high\"","thinkingOffValue":"\"none\"","thinkingTopLevel":true}""" };
        var control = await discovery.ResolveAsync(provider, CancellationToken.None);
        var payload = new Dictionary<string, object?>();
        control.Apply(payload, false);
        Assert.Equal("none", ((JsonElement)payload["reasoning_effort"]!).GetString());
        var kwargs = new Dictionary<string, object?> { ["other"] = 7 };
        payload["chat_template_kwargs"] = kwargs;
        ThinkingControl.Legacy.Apply(payload, true);
        Assert.Equal(7, kwargs["other"]);
        Assert.True(((JsonElement)kwargs["enable_thinking"]!).GetBoolean());
    }

    [Theory]
    [InlineData("{\"thinkingKeyword\":\"messages\",\"thinkingOnValue\":\"true\",\"thinkingOffValue\":\"false\",\"thinkingTopLevel\":true}")]
    [InlineData("{\"thinkingKeyword\":\"thinking\",\"thinkingOnValue\":\"[]\",\"thinkingOffValue\":\"false\"}")]
    [InlineData("{\"thinkingKeyword\":\"thinking\"}")]
    [InlineData("""{"thinkingKeyword":"messages","thinkingOnValue":"true","thinkingOffValue":"false"}""")]
    [InlineData("""{"thinkingKeyword":"thinking_budget","thinkingOnValue":"1","thinkingOffValue":"1.0"}""")]
    public void InvalidOverridesFailValidation(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.False(ThinkingControlDiscovery.ValidateConfiguration(document.RootElement, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public async Task CallerCancellationIsNotCachedAsUnknown()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(_ => "{}"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ResolveAsync(Provider("vllm"), cancellation.Token));
    }

    [Fact]
    public async Task SnapshotPinsControlWhileNewSnapshotsRefreshAfterExpiry()
    {
        var time = new Clock();
        var keyword = "thinking";
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get) return JsonSerializer.Serialize(new { chat_template = keyword });
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonSerializer.Serialize(new { tokens = new[] { body.RootElement.GetProperty("chat_template_kwargs").GetProperty(keyword).GetBoolean() ? 1 : 2 } });
        }), timeProvider: time);
        var provider = Provider("vllm");
        Assert.Equal("thinking", (await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);
        time.Now += TimeSpan.FromMinutes(11);
        keyword = "enable_thinking";
        Assert.Equal("thinking", (await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider with { }, CancellationToken.None)).Keyword);
    }

    [Theory]
    [InlineData(false, "medium")]
    [InlineData(true, "high")]
    public async Task TopLevelEffortRequiresObservableRenderingDifference(bool highOnly, string expectedEffort)
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get) return "{}";
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            if (highOnly && body.RootElement.TryGetProperty("reasoning_effort", out var supplied)
                && supplied.GetString() == "medium") return "{}";
            return JsonSerializer.Serialize(new
            {
                tokens = new[] { body.RootElement.TryGetProperty("reasoning_effort", out var effort)
                && effort.GetString() == "none" ? 2 : 1 }
            });
        }));
        var control = await discovery.ResolveAsync(Provider("vllm"), CancellationToken.None);
        Assert.True(control.IsTopLevel);
        Assert.Equal("reasoning_effort", control.Keyword);
        Assert.Equal(expectedEffort, control.OnValue!.Value.GetString());
    }

    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.TensorFold)]
    public async Task DiscoversOnlyStableDistinctReasoningEffortsAndCaches(string type)
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            requests++;
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var effort = body.RootElement.GetProperty("reasoning_effort").GetString();
            var rendering = effort switch
            {
                "none" => 0,
                "minimal" => 1,
                "low" => 1, // Same observable contract as minimal: deduplicated.
                "medium" => 2,
                "high" => 2,
                "xhigh" => 3,
                "max" => 3,
                _ => -1
            };
            return type is ProviderTypes.Vllm or ProviderTypes.TensorFold
                ? JsonSerializer.Serialize(new { tokens = new[] { rendering } })
                : JsonSerializer.Serialize(new { prompt = $"render-{rendering}" });
        }));
        var provider = Provider(type);

        Assert.Equal(["none", "minimal", "medium", "xhigh"],
            await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        var afterDiscovery = requests;
        Assert.Equal(["none", "minimal", "medium", "xhigh"],
            await discovery.ResolveReasoningEffortsAsync(provider with { }, CancellationToken.None));
        Assert.Equal(afterDiscovery, requests);
    }

    [Fact]
    public async Task UnstableReasoningEffortIsNotAdvertised()
    {
        var high = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var effort = body.RootElement.GetProperty("reasoning_effort").GetString();
            var token = effort == "none" ? 0 : effort == "high" ? ++high : 0;
            return JsonSerializer.Serialize(new { tokens = new[] { token } });
        }));

        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(
            Provider(ProviderTypes.Vllm), CancellationToken.None));
    }

    [Fact]
    public async Task ProvidersDoNotBlockEachOtherAndCancellationAllowsRetry()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new AsyncFactory(async (request, token) =>
        {
            if (request.RequestUri!.Host == "slow")
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        var discovery = new ThinkingControlDiscovery(factory);
        var slow = Provider("vllm") with { BaseUrl = new Uri("http://slow/") };
        using var cancellation = new CancellationTokenSource();
        var pending = discovery.ResolveAsync(slow, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null((await discovery.ResolveAsync(Provider("vllm"), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2))).Keyword);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        // Cancellation releases the snapshot and cache gates; a later attempt can enter again.
        using var retryCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ResolveAsync(slow, retryCancellation.Token));
    }

    [Fact]
    public async Task ConcurrentEquivalentSnapshotsShareOneDiscovery()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            Interlocked.Increment(ref requests);
            string json;
            if (request.Method == HttpMethod.Get)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                json = "{\"chat_template\":\"thinking\"}";
            }
            else
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                json = JsonSerializer.Serialize(new
                {
                    tokens = new[] { body.RootElement.GetProperty("chat_template_kwargs")
                    .GetProperty("thinking").GetBoolean() ? 1 : 2 }
                });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }));
        var provider = Provider("vllm");
        var first = discovery.ResolveAsync(provider, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = discovery.ResolveAsync(provider with { }, CancellationToken.None);
        release.TrySetResult();
        var controls = await Task.WhenAll(first, second);
        Assert.All(controls, control => Assert.Equal("thinking", control.Keyword));
        Assert.Equal(5, requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedMetadataOrRenderingRemainsUnknown(bool oversizedMetadata)
    {
        var oversized = JsonSerializer.Serialize(new
        {
            prompt = new string('x',
            OpenAiCompatibleContextService.MaxMetadataResponseBytes + 1)
        });
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
            (request.Method == HttpMethod.Get) == oversizedMetadata ? oversized : "{}"));
        Assert.Null((await discovery.ResolveAsync(Provider("llama.cpp"), CancellationToken.None)).Keyword);
    }

    [Fact]
    public async Task SaturatedDiscoveryCacheReturnsUnknownAndRecoversAfterCancellation()
    {
        const int capacity = 256;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var block = true;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (_, token) =>
        {
            if (Interlocked.Increment(ref requests) == capacity) entered.TrySetResult();
            if (block) await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }));
        using var cancellation = new CancellationTokenSource();
        var pending = Enumerable.Range(0, capacity)
            .Select(_ => discovery.ResolveAsync(Provider("vllm"), cancellation.Token)).ToArray();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var overflow = await discovery.ResolveAsync(Provider("vllm"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Null(overflow.Keyword);
            Assert.Equal(capacity, Volatile.Read(ref requests));
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(pending));
        }
        block = false;
        Assert.Null((await discovery.ResolveAsync(Provider("vllm"), CancellationToken.None)).Keyword);
        Assert.True(Volatile.Read(ref requests) > capacity);
    }

    [Fact]
    public async Task ServerNormalizedBooleanIsDetectedWithoutTemplateVariable()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get) return "{\"chat_template\":\"{{ messages }}\"}";
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean();
            return JsonSerializer.Serialize(new { prompt = enabled ? "<think>" : "</think>" });
        }));
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(Provider("llama.cpp"), CancellationToken.None)).Keyword);
    }

    [Fact]
    public async Task StableOnButUnstableOffDoesNotEstablishControl()
    {
        var off = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get) return "{}";
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            if (!body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                || !kwargs.TryGetProperty("enable_thinking", out var value)) return "{}";
            return JsonSerializer.Serialize(new { tokens = new[] { value.GetBoolean() ? 1 : 2 + off++ } });
        }));
        Assert.Null((await discovery.ResolveAsync(Provider("vllm"), CancellationToken.None)).Keyword);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n\t")]
    public async Task EmptyOffRenderingDoesNotEstablishControl(string empty)
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get) return "{}";
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            if (!body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                || !kwargs.TryGetProperty("enable_thinking", out var value)) return "{}";
            return JsonSerializer.Serialize(new { prompt = value.GetBoolean() ? "<think>" : empty });
        }));
        Assert.Null((await discovery.ResolveAsync(Provider("llama.cpp"), CancellationToken.None)).Keyword);
    }

    [Fact]
    public void IdentifierMustNotContainTrailingNewline()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            thinkingKeyword = "thinking\n",
            thinkingOnValue = "true",
            thinkingOffValue = "false"
        }));
        Assert.False(ThinkingControlDiscovery.ValidateConfiguration(document.RootElement, out _));
    }

    [Fact]
    public async Task CancellationAccompanyingTransportFailureDoesNotPinUnknown()
    {
        using var cancellation = new CancellationTokenSource();
        var fail = true;
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(_ =>
        {
            requests++;
            if (fail)
            {
                cancellation.Cancel();
                throw new HttpRequestException("Transport failure after cancellation.");
            }
            return "{}";
        }));
        var provider = Provider("vllm");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ResolveAsync(provider, cancellation.Token));
        fail = false;
        var before = requests;
        Assert.Null((await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);
        Assert.True(requests > before);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class AsyncFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new AsyncHandler(response));
    }
    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => response(request, cancellationToken);
    }

    private static ProviderConfig Provider(string type) => new(Guid.NewGuid(), Guid.NewGuid(), "test", type,
        new Uri("http://localhost/"), "model", TimeSpan.FromSeconds(10), true, 0);

    private sealed class Factory(Func<HttpRequestMessage, string> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response));
    }
    private sealed class Handler(Func<HttpRequestMessage, string> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(response(request), Encoding.UTF8, "application/json") });
    }
}
