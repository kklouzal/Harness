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
    // A status read is passive (spec 9.2.4): it reports what is last known, and neither the native client nor HTTP is touched.
    [PostgreSqlFact]
    public async Task CodexStatusAnswersFromLastKnownMetadataWithoutProbing()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"codex-status-{Guid.NewGuid():N}", "Codex status");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var handler = new StubHandler(_ =>
                throw new InvalidOperationException("HTTP transport must not be used for Codex."));
            var provider = new ProviderConfig(
                Guid.NewGuid(),
                owner.Id,
                "Codex subscription",
                ProviderTypes.Codex,
                null,
                "gpt-codex",
                TimeSpan.FromSeconds(30),
                true,
                0);
            var account = new StaticCodexAccountService(new CodexAccountStatus(
                "chatgpt", "owner@example.invalid", "pro", true, true));
            await using var factory = new ProviderFactory(handler, provider, account, owner, connectionString);
            using var client = factory.CreateClient();

            async Task<JsonDocument> ReadAsync()
            {
                using var response = await client.GetAsync("/api/provider/status");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            }

            using (var body = await ReadAsync())
            {
                Assert.Equal(ProviderTypes.Codex, body.RootElement.GetProperty("provider").GetString());
                Assert.Equal(provider.Id, body.RootElement.GetProperty("providerId").GetGuid());
                Assert.Equal("gpt-codex", body.RootElement.GetProperty("model").GetString());
                Assert.Equal("unknown", body.RootElement.GetProperty("status").GetString());
                Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("verifiedAt").ValueKind);
                Assert.Equal("unavailable", body.RootElement.GetProperty("contextCapabilityStatus").GetString());
                Assert.Equal("unavailable", body.RootElement.GetProperty("compatibilityStatus").GetString());
            }

            var statuses = new NativeProviderMetadataStore(configuration);
            var verifiedAt = new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
            await statuses.SaveAccountAsync(owner.Id, ProviderTypes.Codex,
                new NativeAuthStatusReply(true, null, null, null, 1, false), verifiedAt, TestContext.Current.CancellationToken);
            using (var body = await ReadAsync())
            {
                Assert.Equal("signed_in", body.RootElement.GetProperty("status").GetString());
                Assert.Equal(verifiedAt, body.RootElement.GetProperty("verifiedAt").GetDateTimeOffset());
            }

            await statuses.SaveAccountAsync(owner.Id, ProviderTypes.Codex,
                new NativeAuthStatusReply(false, null, null, null, 1, false), verifiedAt.AddSeconds(1), TestContext.Current.CancellationToken);
            using (var body = await ReadAsync())
                Assert.Equal("sign_in_required", body.RootElement.GetProperty("status").GetString());
            using (var perProvider = await client.GetAsync($"/api/providers/{provider.Id}/status"))
            using (var body = JsonDocument.Parse(await perProvider.Content.ReadAsStringAsync()))
                Assert.Equal("sign_in_required", body.RootElement.GetProperty("status").GetString());

            // An interrupted sign-in reads back as needing one, whatever the account was before.
            await statuses.SaveAccountAsync(owner.Id, ProviderTypes.Codex,
                new NativeAuthStatusReply(true, null, null, null, 2, true), verifiedAt.AddSeconds(2), TestContext.Current.CancellationToken);
            using (var body = await ReadAsync())
                Assert.Equal("sign_in_required", body.RootElement.GetProperty("status").GetString());

            Assert.Empty(handler.Requests);
            Assert.Equal(0, account.Reads);
            Assert.Equal(0, ((TestOwnerRuntimes)factory.Services.GetRequiredService<IOwnerRuntimes>()).AcquireAttempts);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [Fact]
    public async Task CapabilitiesSeparateDeclaredVerifiedUnavailableAndUnverifiedTruth()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/prefix/v1/models"
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var provider = new ProviderConfig(
            Guid.NewGuid(),
            null,
            "Shared service",
            ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"),
            "test-model",
            TimeSpan.FromSeconds(30),
            true,
            0);
        await using var factory = new ProviderFactory(handler, provider);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/capabilities");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var verified = (ProviderCapabilities)body.RootElement.GetProperty("verifiedCapabilities").GetInt32();
        var unavailable = (ProviderCapabilities)body.RootElement.GetProperty("unavailableCapabilities").GetInt32();
        var unverified = (ProviderCapabilities)body.RootElement.GetProperty("unverifiedCapabilities").GetInt32();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(verified.HasFlag(ProviderCapabilities.Health));
        Assert.True(unavailable.HasFlag(ProviderCapabilities.ModelCatalog));
        Assert.True(unverified.HasFlag(ProviderCapabilities.Chat));
        Assert.Contains("health", body.RootElement
            .GetProperty("verifiedCapabilityNames").EnumerateArray()
            .Select(item => item.GetString()));
        Assert.Contains("modelCatalog", body.RootElement
            .GetProperty("unavailableCapabilityNames").EnumerateArray()
            .Select(item => item.GetString()));
    }

    // A provider for embeddings or reranking only takes no chat prompts: its capabilities read health and the model list,
    // and never probe the chat template, thinking controls or prompt metrics (props, apply-template, tokenize).
    [Theory]
    [InlineData("embeddings")]
    [InlineData("reranking")]
    public async Task CapabilitiesOfAProviderNotUsedForConversationsProbeNoChatTemplate(string useFor)
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/health" => TensorFoldServerStatsTests.Json("""{"status":"ok"}"""),
            "/prefix/v1/models" => TensorFoldServerStatsTests.Json("""{"object":"list","data":[{"id":"test-model","object":"model"}]}"""),
            _ => TensorFoldServerStatsTests.Json("{}")
        });
        var provider = new ProviderConfig(Guid.NewGuid(), null, "Vectors or scores", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "test-model", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: $$"""{"baseUrl":"http://provider.invalid/prefix/","useFor":"{{useFor}}"}""");
        await using var factory = new ProviderFactory(handler, provider);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/capabilities", TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var verified = (ProviderCapabilities)body.RootElement.GetProperty("verifiedCapabilities").GetInt32();
        var unverified = (ProviderCapabilities)body.RootElement.GetProperty("unverifiedCapabilities").GetInt32();
        Assert.Equal(ProviderCapabilities.Health | ProviderCapabilities.ModelCatalog, verified);
        Assert.True(unverified.HasFlag(ProviderCapabilities.PromptMetrics));
        Assert.Contains("Prompt metrics: not checked; this provider is not used for conversations.",
            body.RootElement.GetProperty("notes").EnumerateArray().Select(note => note.GetString()));
        Assert.All(handler.Requests, item => Assert.Equal(HttpMethod.Get, item.Method));
        Assert.Equal(["/prefix/health", "/prefix/v1/models"], handler.Requests.Select(item => item.Uri.AbsolutePath).Order());
    }

    [Fact]
    public async Task StatusOfAVllmProviderForEmbeddingsReadsItsContextAndProbesNoChatTemplate()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/health" => TensorFoldServerStatsTests.Json("{}"),
            "/prefix/v1/models" => TensorFoldServerStatsTests.Json(
                """{"object":"list","data":[{"id":"test-model","object":"model","max_model_len":8192}]}"""),
            _ => TensorFoldServerStatsTests.Json("{}")
        });
        var provider = new ProviderConfig(Guid.NewGuid(), null, "Vectors", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/prefix/"), "test-model", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: """{"baseUrl":"http://provider.invalid/prefix/","useFor":"embeddings"}""");
        await using var factory = new ProviderFactory(handler, provider);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/status", TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var metadata = body.RootElement.GetProperty("metadata");
        Assert.Equal(8192, metadata.GetProperty("capability").GetProperty("contextMaximum").GetInt32());
        Assert.Contains(OpenAiCompatibleContextService.NotUsedForConversations, text);
        Assert.All(handler.Requests, item => Assert.Equal(HttpMethod.Get, item.Method));
        Assert.DoesNotContain(handler.Requests, item => item.Uri.AbsolutePath.Contains("tokenize", StringComparison.Ordinal));
    }

    // llama-server's props say what the loaded model's template can do. For a model that only embeds, a template without
    // tools is no fault, and the status must not call it incompatible.
    [Fact]
    public async Task StatusOfALlamaCppProviderForEmbeddingsDoesNotJudgeItsChatTemplate()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/health" => TensorFoldServerStatsTests.Json("""{"status":"ok"}"""),
            "/prefix/props" => TensorFoldServerStatsTests.Json(
                """{"default_generation_settings":{"n_ctx":8192},"total_slots":1,"chat_template_caps":{"supports_tools":false}}"""),
            _ => TensorFoldServerStatsTests.Json("{}")
        });
        var provider = new ProviderConfig(Guid.NewGuid(), null, "Vectors", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "test-model", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: """{"baseUrl":"http://provider.invalid/prefix/","useFor":"embeddings"}""");
        await using var factory = new ProviderFactory(handler, provider);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/status", TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var metadata = body.RootElement.GetProperty("metadata");
        Assert.Equal(8192, metadata.GetProperty("capability").GetProperty("contextMaximum").GetInt32());
        Assert.Equal("unavailable", metadata.GetProperty("compatibility").GetProperty("status").GetString());
        Assert.Equal(OpenAiCompatibleContextService.NotUsedForConversations,
            metadata.GetProperty("compatibility").GetProperty("detail").GetString());
    }

    // These probes would launch a native client, so a native provider's capabilities stay unverified until real use.
    [PostgreSqlFact]
    public async Task NativeCapabilitiesStayUnverifiedAndProbeNothing()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"codex-caps-{Guid.NewGuid():N}", "Codex capabilities"));
        var handler = new StubHandler(_ =>
            throw new InvalidOperationException("HTTP transport must not be used for Codex."));
        var provider = new ProviderConfig(
            Guid.NewGuid(),
            owner.Id,
            "Codex subscription",
            ProviderTypes.Codex,
            null,
            "gpt-codex",
            TimeSpan.FromSeconds(30),
            true,
            0);
        var account = new StaticCodexAccountService(new CodexAccountStatus(
            "chatgpt", "owner@example.invalid", "pro", true, true));
        await using var factory = new ProviderFactory(handler, provider, account, owner, connectionString);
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
        Assert.Equal(0, account.Reads);

        // An explicit refresh verifies what it can, and the next passive read reports its result.
        using (var refresh = await client.PostAsync("/api/account/providers/codex/refresh", null))
            Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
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
        Assert.Equal(1, account.Reads);
        await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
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
            ["compatibilityStatus", "contextCapabilityStatus", "contextMaximum", "exactPromptCountingStatus", "model", "provider", "providerId", "providerRuntime", "reservedCompletionTokens", "status"],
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
        var tensorFold = new ProviderConfig(
            Guid.Parse("8d0a8a43-9f8e-4b7a-8a4d-5f0e2f3c1a11"), null, "TensorFold",
            ProviderTypes.TensorFold, new Uri("http://provider.invalid/prefix/v1/"), "test-model",
            TimeSpan.FromSeconds(120), true, 0);
        // Volatile server load is for operators.
        await using var factory = new ProviderFactory(handler, tensorFold,
            user: TestApplicationFactory.User with { Role = AccountRoles.Administrator });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/provider/status", TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(text);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("reachable", body.RootElement.GetProperty("status").GetString());
        // The type is the kind; the id names the registered provider (Settings matches it to the instance default).
        Assert.Equal(ProviderTypes.TensorFold, body.RootElement.GetProperty("provider").GetString());
        Assert.Equal(tensorFold.Id, body.RootElement.GetProperty("providerId").GetGuid());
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

        await using var ordinaryFactory = new ProviderFactory(handler, tensorFold);
        using var ordinaryClient = ordinaryFactory.CreateClient();
        using var ordinary = await ordinaryClient.GetAsync("/api/provider/status", TestContext.Current.CancellationToken);
        using var ordinaryBody = JsonDocument.Parse(await ordinary.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(JsonValueKind.Null, ordinaryBody.RootElement.GetProperty("providerRuntime").ValueKind);
        Assert.Single(handler.Requests, item => item.Uri.AbsolutePath == "/prefix/v1/stats");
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

        var status = await probe.GetStatusAsync(provider, CancellationToken.None);
        Assert.Equal(ProviderHealthState.Unavailable, status.State);
        Assert.Equal("The server did not answer its health check within 0.1 s. It may be starting, overloaded or unreachable at this address.", status.Detail);

        Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    public static TheoryData<int, string> RefusedHealthChecks => new()
    {
        { 401, "It requires authentication: check the provider's credential in Settings → Providers." },
        { 404, "The address answers but has no health route: check the Base URL (the server address without /v1) and that the provider type matches the server." },
        { 503, "The server is up but not ready; its model may still be loading." },
        { 500, "Check the server's own log." },
    };

    [Theory]
    [MemberData(nameof(RefusedHealthChecks))]
    public async Task ProviderStatus_SaysWhyAnUnavailableProviderIsUnavailable_WithoutRepeatingTheServer(int code, string advice)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("sensitive body") });
        await using var factory = new ProviderFactory(handler);
        using var client = factory.CreateClient();

        var text = await client.GetStringAsync("/api/providers/324691ef-c96e-4375-a08d-215189fb6964/status", TestContext.Current.CancellationToken);
        using var body = JsonDocument.Parse(text);

        Assert.Equal("unavailable", body.RootElement.GetProperty("status").GetString());
        Assert.Equal($"The server answered its health check (GET /health) with HTTP {code}. {advice}", body.RootElement.GetProperty("detail").GetString());
        Assert.DoesNotContain("provider.invalid", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", text, StringComparison.Ordinal);
    }

    // Ollama, LM Studio, or a proxy that passes only /v1: judged by the missing route alone, one outage would never end.
    [Theory]
    [InlineData(404, 200, null)]
    [InlineData(405, 200, null)]
    [InlineData(404, 502, "The server answered its model list (GET /v1/models) with HTTP 502. Check the server's own log.")]
    [InlineData(404, 401, "The server answered its model list (GET /v1/models) with HTTP 401. It requires authentication: check the provider's credential in Settings → Providers.")]
    [InlineData(503, 200, "The server answered its health check (GET /health) with HTTP 503. The server is up but not ready; its model may still be loading.")]
    public async Task ProviderStatus_OfAServerWithoutAHealthRouteIsThatOfItsModelList(int health, int models, string? detail)
    {
        var handler = new StubHandler(request => new HttpResponseMessage((HttpStatusCode)(request.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.Ordinal) ? health : models)));
        var provider = new ProviderConfig(Guid.NewGuid(), null, "Test", ProviderTypes.Vllm, new Uri("http://provider.invalid/prefix/"), "m", TimeSpan.FromSeconds(30), true, 0);

        var status = await new ProviderStatusProbe(new StubHttpClientFactory(handler)).GetStatusAsync(provider, TestContext.Current.CancellationToken);

        Assert.Equal((detail is null ? ProviderHealthState.Reachable : ProviderHealthState.Unavailable, detail), (status.State, status.Detail));
        Assert.Equal(health == 503 ? ["/prefix/health"] : new[] { "/prefix/health", "/prefix/v1/models" }, handler.Requests.Select(item => item.Uri.AbsolutePath));
    }

    [Fact]
    public async Task ProviderStatus_NamesTheTransportFailure_AndHasNoDetailWhenReachable()
    {
        var failures = new (HttpRequestError Error, string Reason)[]
        {
            (HttpRequestError.NameResolutionError, "its host name did not resolve"),
            (HttpRequestError.ConnectionError, "the connection was refused or timed out"),
            (HttpRequestError.SecureConnectionError, "the TLS connection failed; check the https address and the server's certificate"),
        };
        foreach (var (error, reason) in failures)
        {
            var failing = new StubHandler(_ => throw new HttpRequestException(error, "sensitive provider.invalid text"));
            await using var factory = new ProviderFactory(failing);
            using var client = factory.CreateClient();
            var text = await client.GetStringAsync("/api/providers/324691ef-c96e-4375-a08d-215189fb6964/status", TestContext.Current.CancellationToken);
            using var body = JsonDocument.Parse(text);
            Assert.Equal("unavailable", body.RootElement.GetProperty("status").GetString());
            Assert.Equal($"The server could not be reached: {reason}. Check that it is running and the Base URL in Settings → Providers.",
                body.RootElement.GetProperty("detail").GetString());
            Assert.DoesNotContain("sensitive", text, StringComparison.Ordinal);
        }

        var unusable = await new ProviderStatusProbe(new StubHttpClientFactory(new StubHandler(_ =>
                throw new ProviderCredentialUnavailableException("The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers."))))
            .GetStatusAsync(new ProviderConfig(Guid.NewGuid(), null, "Test", ProviderTypes.LlamaCpp, new Uri("http://provider.invalid/"), "m", TimeSpan.FromSeconds(30), true, 0),
                TestContext.Current.CancellationToken);
        Assert.Equal("The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers. Nothing was sent to the server.", unusable.Detail);

        // A key file that cannot be read: the status, which any account that may use the provider reads, names no server path.
        var keyless = await new ProviderStatusProbe(new StubHttpClientFactory(new StubHandler(_ =>
                throw new ProviderCredentialUnavailableException(
                    "The provider's credential cannot be used. the key file (Credentials:KeyPath) could not be read: Access to the path '/etc/harness/key' is denied. See docs/configuration.md.",
                    ProviderCredentialStore.CredentialKeyUnavailableStatus))))
            .GetStatusAsync(new ProviderConfig(Guid.NewGuid(), null, "Test", ProviderTypes.LlamaCpp, new Uri("http://provider.invalid/"), "m", TimeSpan.FromSeconds(30), true, 0),
                TestContext.Current.CancellationToken);
        Assert.Equal($"{ProviderCredentialStore.CredentialKeyUnavailableStatus} Nothing was sent to the server.", keyless.Detail);

        // The server answered, with a redirect the pipeline refused: the status says so without naming the target.
        var redirected = await new ProviderStatusProbe(new StubHttpClientFactory(new StubHandler(_ =>
                throw new ProviderRedirectRefusedException("The provider redirected a request to another origin (http://elsewhere.test)."))))
            .GetStatusAsync(new ProviderConfig(Guid.NewGuid(), null, "Test", ProviderTypes.LlamaCpp, new Uri("http://provider.invalid/"), "m", TimeSpan.FromSeconds(30), true, 0),
                TestContext.Current.CancellationToken);
        Assert.Equal(ProviderRedirectRefusedException.StatusDetail, redirected.Detail);

        var healthy = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        await using var reachable = new ProviderFactory(healthy);
        using var reachableClient = reachable.CreateClient();
        using var ok = JsonDocument.Parse(await reachableClient.GetStringAsync("/api/providers/324691ef-c96e-4375-a08d-215189fb6964/status", TestContext.Current.CancellationToken));
        Assert.Equal("reachable", ok.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, ok.RootElement.GetProperty("detail").ValueKind);
    }

    // A provider that answers a status read need not wait for its outage's next scheduled attempt (up to 90 s): the
    // read asks the prober to check now. Without an outage, or when the provider does not answer, nothing is probed.
    [Fact]
    public async Task ProviderStatus_ThatFindsTheProviderReachableProbesItsOpenOutageAtOnce()
    {
        var providerId = Guid.Parse("324691ef-c96e-4375-a08d-215189fb6964");
        var reachable = true;
        var handler = new StubHandler(_ => reachable
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        // Manual time that never advances: the outage's own schedule (first attempt after 30 s) cannot fire here.
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero));
        var probe = new ProviderOutageTests.ScriptedProbe();
        await using var tracker = new ProviderOutageTracker(probe, new ProviderOutageTests.RecordingOutageStore(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderOutageTracker>.Instance, time);
        await using var factory = new ProviderFactory(handler, configure: services =>
        {
            services.RemoveAll<ProviderOutageTracker>();
            services.AddSingleton(tracker);
        });
        using var client = factory.CreateClient();
        async Task<string?> StatusAsync()
        {
            using var body = JsonDocument.Parse(await client.GetStringAsync($"/api/providers/{providerId}/status", TestContext.Current.CancellationToken));
            return body.RootElement.GetProperty("status").GetString();
        }

        // No outage: a reachable answer has nothing to probe.
        Assert.Equal("reachable", await StatusAsync());
        Assert.Equal(0, probe.Calls(providerId));
        Assert.False(tracker.IsDown(providerId));

        var provider = new ProviderConfig(providerId, null, "Default chat", ProviderTypes.LlamaCpp, new Uri("http://provider.invalid/prefix/"),
            "test-model", TimeSpan.FromSeconds(120), true, 0);
        await tracker.ReportAsync(provider, Guid.NewGuid(), new(ProviderTransientRetry.FailureKind.Connection, null, null), CancellationToken.None);
        await ProviderOutageTests.Eventually(() => time.PendingTimers == 1);
        Assert.Equal(0, probe.Calls(providerId));

        // An unreachable answer leaves the outage to its schedule.
        reachable = false;
        Assert.Equal("unavailable", await StatusAsync());
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(0, probe.Calls(providerId));
        Assert.Equal(0, tracker.Get(providerId)!.FailedAttempts);

        // A reachable answer: the prober checks now (its scripted answer is "up"), and the outage ends with no time passing.
        reachable = true;
        probe.Next(providerId, ProviderProbeResult.Up(provider));
        Assert.Equal("reachable", await StatusAsync());
        await ProviderOutageTests.Eventually(() => !tracker.IsDown(providerId));
        Assert.Equal(1, probe.Calls(providerId));
        Assert.Equal(0, time.Elapsed.Ticks);
    }

    // The speech types have a health check of their own (GET v1/models): no /health request, no prompt metadata.
    [Theory]
    [InlineData(ProviderTypes.OpenAiSpeechToText)]
    [InlineData(ProviderTypes.OpenAiTextToSpeech)]
    public async Task ProviderStatus_OfASpeechProviderAsksForItsModelListAndSaysWhyItIsUnavailable(string type)
    {
        var id = Guid.NewGuid();
        var provider = new ProviderConfig(id, null, "Speech", type, new Uri("http://provider.invalid/prefix/"), "speech-model",
            TimeSpan.FromSeconds(120), true, 0, ConfigurationJson: """{"baseUrl":"http://provider.invalid/prefix/","defaultVoice":"voice"}""");
        var answer = HttpStatusCode.NotFound;
        var handler = new StubHandler(_ => new HttpResponseMessage(answer) { Content = new StringContent("sensitive body") });
        await using var factory = new ProviderFactory(handler, provider);
        using var client = factory.CreateClient();

        using (var reachable = JsonDocument.Parse(await client.GetStringAsync($"/api/providers/{id}/status", TestContext.Current.CancellationToken)))
        {
            Assert.Equal(["detail", "metadata", "providerId", "purposes", "status"], reachable.RootElement.EnumerateObject().Select(x => x.Name).Order());
            Assert.Equal("reachable", reachable.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, reachable.RootElement.GetProperty("detail").ValueKind);
            Assert.Equal(JsonValueKind.Null, reachable.RootElement.GetProperty("metadata").ValueKind);
        }
        Assert.Equal([(HttpMethod.Get, new Uri("http://provider.invalid/prefix/v1/models"))], handler.Requests);

        answer = HttpStatusCode.Unauthorized;
        var text = await client.GetStringAsync($"/api/providers/{id}/status", TestContext.Current.CancellationToken);
        using var refused = JsonDocument.Parse(text);
        Assert.Equal("unavailable", refused.RootElement.GetProperty("status").GetString());
        Assert.Equal("The server answered GET /v1/models with HTTP 401. It requires authentication: check the provider's credential in Settings → Providers.",
            refused.RootElement.GetProperty("detail").GetString());
        Assert.DoesNotContain("provider.invalid", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", text, StringComparison.Ordinal);

        // The capability summary agrees.
        answer = HttpStatusCode.OK;
        using var capabilities = JsonDocument.Parse(await client.GetStringAsync($"/api/providers/{id}/capabilities", TestContext.Current.CancellationToken));
        Assert.Contains("health", capabilities.RootElement.GetProperty("declaredCapabilityNames").EnumerateArray().Select(name => name.GetString()));
        Assert.Contains("health", capabilities.RootElement.GetProperty("verifiedCapabilityNames").EnumerateArray().Select(name => name.GetString()));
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
        // Start the test host and its request pipeline first (an unrouted request touches no provider), so only the status
        // request is timed: under a loaded full-suite run, first-request startup alone came within 0.1 s of the bound.
        using (await client.GetAsync("/api/status-probe-warmup-unrouted")) { }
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
        ICodexAccountService? codexAccountService = null,
        CurrentUser? user = null,
        string? connectionString = null,
        Action<IServiceCollection>? configure = null) : HarnessWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = connectionString ?? NoDatabase,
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
                services.AddSingleton(new CurrentIdentity(user ?? TestApplicationFactory.User));
                services.AddSingleton<IProviderRegistryReader>(new StaticProviderRegistryReader(
                    provider ?? new ProviderConfig(
                        Guid.Parse("324691ef-c96e-4375-a08d-215189fb6964"),
                        null,
                        "Default chat",
                        "llama.cpp",
                        new Uri("http://provider.invalid/prefix/"),
                        "test-model",
                        TimeSpan.FromSeconds(120),
                        true,
                        0)));
                if (codexAccountService is not null)
                    NativeAdapters.UseInProcessWorker(services, new InProcessNativeWorker(codexAccountService), durableMetadata: connectionString is not null);
                services.AddSingleton<IRuntimeSettingsAccessor>(new StaticRuntimeSettingsAccessor(4096));
                // The static registry above has no credential columns behind it.
                if (connectionString is null) services.AddSingleton<IProviderCredentialSource>(NoProviderCredentials.Instance);
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
                services.AddHttpClient(OpenAiSpeechTransport.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
                configure?.Invoke(services);
            });
        }
    }

    private sealed class StaticCodexAccountService(CodexAccountStatus status) : ICodexAccountService
    {
        internal int Reads { get; private set; }

        public Task<CodexLoginCompletion> CancelLoginAsync(
            string loginId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(status);
        }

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
