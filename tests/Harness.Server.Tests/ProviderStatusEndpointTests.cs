using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderStatusEndpointTests
{
    [Fact]
    public async Task CodexStatusUsesAppServerAccountWithoutHttpAdapterResolution()
    {
        var handler = new StubHandler(_ =>
            throw new InvalidOperationException("HTTP transport must not be used for Codex."));
        var provider = new ProviderConfig(
            Guid.NewGuid(),
            TestApplicationFactory.User.Id,
            "Codex subscription",
            ProviderTypes.Codex,
            null,
            "gpt-codex",
            TimeSpan.FromSeconds(30),
            true,
            0);
        await using var factory = new ProviderFactory(
            handler,
            provider,
            new StaticCodexAccountService(new CodexAccountStatus(
                "chatgpt", "owner@example.invalid", "pro", true, true)));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/provider/status");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ProviderTypes.Codex, body.RootElement.GetProperty("provider").GetString());
        Assert.Equal("gpt-codex", body.RootElement.GetProperty("model").GetString());
        // A passive read checked nothing, so it says so: it neither starts the Pod nor claims a signed-in or signed-out account.
        Assert.Equal("unverified", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(0, ((TestOwnerRuntimes)factory.Services.GetRequiredService<IOwnerRuntimes>()).AcquireAttempts);
        Assert.Equal("unavailable", body.RootElement.GetProperty("contextCapabilityStatus").GetString());
        Assert.Equal("unavailable", body.RootElement.GetProperty("compatibilityStatus").GetString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CapabilitiesSeparateDeclaredVerifiedUnavailableAndUnverifiedTruth()
    {
        var handler = new StubHandler(_ =>
            throw new InvalidOperationException("HTTP transport must not be used for Codex."));
        var provider = new ProviderConfig(
            Guid.NewGuid(),
            TestApplicationFactory.User.Id,
            "Codex subscription",
            ProviderTypes.Codex,
            null,
            "gpt-codex",
            TimeSpan.FromSeconds(30),
            true,
            0);
        await using var factory = new ProviderFactory(
            handler,
            provider,
            new StaticCodexAccountService(new CodexAccountStatus(
                "chatgpt", "owner@example.invalid", "pro", true, true)));
        using var client = factory.CreateClient();

        // The capabilities read is passive: before anything is verified, none of this can be known.
        using (var passive = await client.GetAsync($"/api/providers/{provider.Id}/capabilities"))
        {
            using var before = JsonDocument.Parse(await passive.Content.ReadAsStringAsync());
            var names = before.RootElement.GetProperty("unverifiedCapabilityNames").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Contains("health", names);
            Assert.Contains("authentication", names);
            Assert.Contains("modelCatalog", before.RootElement.GetProperty("unavailableCapabilityNames").EnumerateArray().Select(item => item.GetString()));
        }
        Assert.Equal(0, ((TestOwnerRuntimes)factory.Services.GetRequiredService<IOwnerRuntimes>()).AcquireAttempts);

        // An explicit refresh verifies what it can, and the next passive read reports its result.
        using (var refresh = await client.PostAsync($"/api/providers/{provider.Id}/refresh", null))
        {
            Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
            using var refreshed = JsonDocument.Parse(await refresh.Content.ReadAsStringAsync());
            Assert.Equal("reachable", refreshed.RootElement.GetProperty("status").GetString());
        }
        Assert.Contains(((TestOwnerRuntimes)factory.Services.GetRequiredService<IOwnerRuntimes>()).Acquired, item => item.Purpose == OwnerRuntimePurpose.Native);

        using var response = await client.GetAsync(
            $"/api/providers/{provider.Id}/capabilities");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var verified = (ProviderCapabilities)body.RootElement
            .GetProperty("verifiedCapabilities").GetInt32();
        var unavailable = (ProviderCapabilities)body.RootElement
            .GetProperty("unavailableCapabilities").GetInt32();
        var unverified = (ProviderCapabilities)body.RootElement
            .GetProperty("unverifiedCapabilities").GetInt32();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(unverified.HasFlag(ProviderCapabilities.Health));
        Assert.True(verified.HasFlag(ProviderCapabilities.Authentication));
        Assert.True(unavailable.HasFlag(ProviderCapabilities.ModelCatalog));
        Assert.True(unverified.HasFlag(ProviderCapabilities.Chat));
        Assert.True(unverified.HasFlag(ProviderCapabilities.InlineToolExecution));
        Assert.Contains("authentication", body.RootElement
            .GetProperty("verifiedCapabilityNames").EnumerateArray()
            .Select(item => item.GetString()));
        Assert.Contains("modelCatalog", body.RootElement
            .GetProperty("unavailableCapabilityNames").EnumerateArray()
            .Select(item => item.GetString()));
        Assert.Contains("inlineToolExecution", body.RootElement
            .GetProperty("unverifiedCapabilityNames").EnumerateArray()
            .Select(item => item.GetString()));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Status_UsesExactHealthGet_AndReturnsCompactReachableShape()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var factory = new ProviderFactory(handler);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/provider/status");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            ["compatibilityStatus", "contextCapabilityStatus", "contextMaximum", "exactPromptCountingStatus", "model", "provider", "providerRuntime", "reservedCompletionTokens", "status"],
            body.RootElement.EnumerateObject().Select(x => x.Name).Order());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("providerRuntime").ValueKind);
        Assert.Equal("llama.cpp", body.RootElement.GetProperty("provider").GetString());
        Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("reachable", body.RootElement.GetProperty("status").GetString());
        Assert.Equal("unavailable", body.RootElement.GetProperty("contextCapabilityStatus").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("contextMaximum").ValueKind);
        Assert.Equal("not_probed", body.RootElement.GetProperty("exactPromptCountingStatus").GetString());
        Assert.Equal("unavailable", body.RootElement.GetProperty("compatibilityStatus").GetString());
        Assert.Equal(4096, body.RootElement.GetProperty("reservedCompletionTokens").GetInt32());
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, item => Assert.Equal(HttpMethod.Get, item.Method));
        Assert.Equal(
            [
                "http://provider.invalid/prefix/health",
                "http://provider.invalid/prefix/props",
                "http://provider.invalid/prefix/v1/models"
            ],
            handler.Requests.Select(item => item.Uri.AbsoluteUri).Order());
        Assert.DoesNotContain(handler.Requests, item =>
            item.Uri.AbsolutePath.EndsWith("/apply-template", StringComparison.Ordinal)
            || item.Uri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal));
        Assert.DoesNotContain("provider.invalid", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // Production TensorFold before stats v1 answers /v1/stats with 404: the status
    // stays successful and reports only that the runtime view is unsupported.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TensorFoldStatusAddsTheServerRuntimeViewOrItsAbsence(bool statsServed)
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/health" => TensorFoldServerStatsTests.Json(
                "{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":8192}"),
            "/prefix/v1/models" => TensorFoldServerStatsTests.Json("{\"data\":[{\"id\":\"test-model\"}]}"),
            "/prefix/v1/tokenize" => TensorFoldServerStatsTests.Json(
                "{\"count\":5,\"model\":\"test-model\",\"context_length\":8192,\"harness_tokenizer_version\":1}"),
            "/prefix/v1/stats" when statsServed => TensorFoldServerStatsTests.Json(TensorFoldServerStatsTests.StatsV1),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        await using var factory = new ProviderFactory(handler, new ProviderConfig(
            Guid.Parse("8d0a8a43-9f8e-4b7a-8a4d-5f0e2f3c1a11"), TestApplicationFactory.User.Id, "TensorFold",
            ProviderTypes.TensorFold, new Uri("http://provider.invalid/prefix/v1/"), "test-model",
            TimeSpan.FromSeconds(120), true, 0));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/provider/status", TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("reachable", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(8192, body.RootElement.GetProperty("contextMaximum").GetInt32());
        var runtime = body.RootElement.GetProperty("providerRuntime");
        Assert.True(DateTimeOffset.TryParse(runtime.GetProperty("observedAt").GetString(),
            System.Globalization.CultureInfo.InvariantCulture, out _));
        if (statsServed)
        {
            Assert.Equal("available", runtime.GetProperty("status").GetString());
            Assert.Equal("0.6.7", runtime.GetProperty("serverVersion").GetString());
            Assert.Equal("3f9c2a", runtime.GetProperty("instanceId").GetString());
            Assert.Equal(4, runtime.GetProperty("lanes").GetInt32());
            Assert.Equal(1, runtime.GetProperty("requestsRunning").GetInt64());
            Assert.Equal(0, runtime.GetProperty("requestsWaiting").GetInt64());
            Assert.Equal(0.25, runtime.GetProperty("kvUsageRatio").GetDouble());
            Assert.Equal(8, runtime.GetProperty("prefixCacheCapacity").GetInt32());
            Assert.Equal("1 in flight, 1/4 lanes running, 0 waiting", runtime.GetProperty("backgroundDeferral").GetString());
        }
        else
        {
            Assert.Equal("unsupported", runtime.GetProperty("status").GetString());
            Assert.All(runtime.EnumerateObject().Where(item => item.Name is not ("status" or "observedAt")),
                item => Assert.Equal(JsonValueKind.Null, item.Value.ValueKind));
        }
        Assert.Single(handler.Requests, item => item.Uri.AbsolutePath == "/prefix/v1/stats");
        Assert.DoesNotContain("provider.invalid", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Status_ReturnsUnavailableForNonSuccess(HttpStatusCode providerStatus)
    {
        await AssertUnavailableAsync(new StubHandler(_ => new HttpResponseMessage(providerStatus)));
    }

    [Fact]
    public async Task Status_ReturnsUnavailableForNetworkFailure()
    {
        await AssertUnavailableAsync(new StubHandler(_ => throw new HttpRequestException("sensitive provider detail")));
    }

    [Fact]
    public async Task Status_ReturnsUnavailableForBoundedTimeout()
    {
        // Measure the status request only: test-host startup is not part of the probe bound.
        var elapsed = await AssertUnavailableAsync(new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StatusProbe_RespectsShorterConfiguredProviderTimeout()
    {
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var probe = new ProviderStatusProbe(new StubHttpClientFactory(handler));
        var provider = new ProviderConfig(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Short timeout provider",
            ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"),
            "test-model",
            TimeSpan.FromMilliseconds(100),
            true,
            0);
        var started = DateTime.UtcNow;

        Assert.Equal(ProviderHealthState.Unavailable,
            await probe.GetStatusAsync(provider, CancellationToken.None));

        Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task StatusProbe_PropagatesCallerCancellation()
    {
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var probe = new ProviderStatusProbe(new StubHttpClientFactory(handler));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Test", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "test-model",
            TimeSpan.FromSeconds(120), true, 0);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            probe.GetStatusAsync(provider, cancellation.Token));
    }

    [Fact]
    public async Task Readiness_RemainsDatabaseOnly()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        await using var factory = new ProviderFactory(handler);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Null(handler.Method);
    }

    private static async Task<TimeSpan> AssertUnavailableAsync(StubHandler handler)
    {
        await using var factory = new ProviderFactory(handler);
        using var client = factory.CreateClient();
        var request = System.Diagnostics.Stopwatch.StartNew();
        using var response = await client.GetAsync("/api/provider/status");
        var elapsed = request.Elapsed;
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("unavailable", body.RootElement.GetProperty("status").GetString());
        Assert.DoesNotContain("provider.invalid", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", text, StringComparison.Ordinal);
        return elapsed;
    }

    private sealed class ProviderFactory(
        StubHandler handler,
        ProviderConfig? provider = null,
        ICodexAccountService? codexAccountService = null) : HarnessWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["LlamaCpp:BaseUrl"] = "http://provider.invalid/prefix/",
                    ["LlamaCpp:Model"] = "test-model",
                    ["LlamaCpp:RequestTimeoutSeconds"] = "120"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<CurrentIdentity>();
                services.RemoveAll<IProviderRegistryReader>();
                services.RemoveAll<IRuntimeSettingsAccessor>();
                services.AddSingleton(new CurrentIdentity(TestApplicationFactory.User));
                services.AddSingleton<IProviderRegistryReader>(new StaticProviderRegistryReader(
                    provider ?? new ProviderConfig(
                        Guid.Parse("324691ef-c96e-4375-a08d-215189fb6964"),
                        TestApplicationFactory.User.Id,
                        "Default chat",
                        "llama.cpp",
                        new Uri("http://provider.invalid/prefix/"),
                        "test-model",
                        TimeSpan.FromSeconds(120),
                        true,
                        0)));
                if (codexAccountService is not null)
                    NativeAdapters.UseInProcessWorker(services, new InProcessNativeWorker(codexAccountService));
                services.AddSingleton<IRuntimeSettingsAccessor>(new StaticRuntimeSettingsAccessor(4096));
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        }
    }

    private sealed class StaticCodexAccountService(CodexAccountStatus status) : ICodexAccountService
    {
        public Task<CodexLoginCompletion> CancelLoginAsync(
            string loginId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(status);

        public Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
            string? cursor = null,
            uint? limit = null,
            bool? includeHidden = null,
            CancellationToken cancellationToken = default) =>
            throw new ProviderUnavailableException("Model listing is unavailable in this fixture.");

        public Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Login is not expected.");

        public Task<CodexLoginCompletion> PollLoginCompletionAsync(
            string loginId,
            TimeSpan wait,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Login polling is not expected.");
    }

    private sealed class StaticProviderRegistryReader(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);

        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);

        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;
        private readonly object _gate = new();

        internal StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request))) { }

        internal StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) =>
            _response = response;

        internal List<(HttpMethod Method, Uri Uri)> Requests { get; } = [];
        internal HttpMethod? Method => Requests.LastOrDefault().Method;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate) Requests.Add((request.Method, request.RequestUri!));
            return _response(request, cancellationToken);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }
}
