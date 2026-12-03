using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderModelEndpointTests
{
    [Theory]
    [InlineData(ProviderTypes.LlamaCpp, "n_ctx")]
    [InlineData(ProviderTypes.Vllm, "max_model_len")]
    public async Task HttpProviders_ReturnModelIdsAndOnlySupportedRuntimeContext(
        string providerType,
        string runtimeContextField)
    {
        var provider = Provider(providerType);
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/prefix/v1/models"
            ? Json($$"""
                {"data":[
                  {"id":"runtime-model","{{runtimeContextField}}":8192,"n_ctx_train":131072},
                  {"id":"training-only","n_ctx_train":262144}
                ]}
                """)
            : Json("{}"));
        await using var factory = new CatalogFactory(provider, handler, new StubCodexAccountService());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(providerType, body.RootElement.GetProperty("providerType").GetString());
        Assert.Equal("available", body.RootElement.GetProperty("availability").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("error").ValueKind);
        var models = body.RootElement.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(["runtime-model", "training-only"], models.Select(model => model.GetProperty("id").GetString()));
        Assert.Equal(8192, models[0].GetProperty("contextMaximum").GetInt32());
        Assert.Equal(JsonValueKind.Null, models[1].GetProperty("contextMaximum").ValueKind);
        Assert.Equal(JsonValueKind.Null, models[0].GetProperty("name").ValueKind);
        Assert.Equal(JsonValueKind.Null, models[0].GetProperty("supportedReasoningEfforts").ValueKind);
        Assert.Equal(JsonValueKind.Null, models[0].GetProperty("isDefault").ValueKind);
        Assert.Equal(["/prefix/v1/models"], handler.Paths);
    }

    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    public async Task HttpProviders_AdvertisePinnedControlsWithStablePreparation(string providerType)
    {
        foreach (var (template, efforts, graded) in new[]
        {
            (ProviderThinkingFixtures.Qwen3Template, new[] { "off", "on" }, false),
            (ProviderThinkingFixtures.GptOssTemplate, new[] { "low", "medium", "high" }, true)
        })
        {
            var provider = Provider(providerType);
            var metadataPath = providerType == ProviderTypes.Vllm ? "/prefix/tokenizer_info" : "/prefix/props";
            var preparationPath = providerType == ProviderTypes.Vllm ? "/prefix/tokenize" : "/prefix/apply-template";
            var handler = new StubHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/prefix/v1/models")
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return Json("{\"data\":[{\"id\":\"runtime-model\",\"max_model_len\":8192}]}");
                }
                if (path == metadataPath)
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.Null(request.Content);
                    return Json(JsonSerializer.Serialize(new { chat_template = template }));
                }
                Assert.Equal(preparationPath, path);
                Assert.Equal(HttpMethod.Post, request.Method);
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var root = body.RootElement;
                Assert.Equal("runtime-model", root.GetProperty("model").GetString());
                Assert.Equal("user", root.GetProperty("messages")[0].GetProperty("role").GetString());
                Assert.Equal("Reply briefly.", root.GetProperty("messages")[0].GetProperty("content").GetString());
                Assert.True(root.GetProperty("add_generation_prompt").GetBoolean());
                Assert.False(root.GetProperty("add_special_tokens").GetBoolean());
                int rendering;
                if (graded)
                {
                    var control = providerType == ProviderTypes.Vllm
                        ? root.GetProperty("chat_template_kwargs") : root;
                    var effort = control.GetProperty("reasoning_effort").GetString();
                    Assert.Contains(effort, efforts);
                    if (providerType == ProviderTypes.Vllm)
                    {
                        Assert.False(root.TryGetProperty("reasoning_effort", out _));
                        Assert.True(control.GetProperty("enable_thinking").GetBoolean());
                    }
                    else Assert.False(root.TryGetProperty("chat_template_kwargs", out _));
                    rendering = Array.IndexOf(efforts, effort) + 1;
                }
                else
                {
                    Assert.False(root.TryGetProperty("reasoning_effort", out _));
                    rendering = root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean() ? 1 : 2;
                }
                return providerType == ProviderTypes.Vllm
                    ? Json(JsonSerializer.Serialize(new { tokens = new[] { rendering } }))
                    : Json(JsonSerializer.Serialize(new { prompt = $"render-{rendering}" }));
            });
            await using var factory = new CatalogFactory(provider, handler, new StubCodexAccountService());
            using var client = factory.CreateClient();

            using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("available", body.RootElement.GetProperty("availability").GetString());
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("error").ValueKind);
            var model = Assert.Single(body.RootElement.GetProperty("models").EnumerateArray());
            Assert.Equal("runtime-model", model.GetProperty("id").GetString());
            Assert.Equal(efforts, model.GetProperty("supportedReasoningEfforts").EnumerateArray().Select(value => value.GetString()));
            if (graded) Assert.Equal(JsonValueKind.Null, model.GetProperty("reasoningEffortAliases").ValueKind);
            else Assert.Equal("off", model.GetProperty("reasoningEffortAliases").GetProperty("none").GetString());
            Assert.Equal(new[] { "/prefix/v1/models", metadataPath }
                .Concat(Enumerable.Repeat(preparationPath, efforts.Length * 2)), handler.Paths);
        }
    }

    // A passive read reports what is last known and starts nothing; the owner's explicit refresh lists live and remembers it.
    private static async Task<string> RefreshAsync(HttpClient client)
    {
        using var refresh = await client.PostAsync("/api/account/providers/codex/refresh", null);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        return await refresh.Content.ReadAsStringAsync();
    }

    private static bool RefreshFailed(string view)
    {
        using var body = JsonDocument.Parse(view);
        return body.RootElement.GetProperty("kinds").EnumerateArray().Single(kind => kind.GetProperty("kind").GetString() == ProviderTypes.Codex)
            .GetProperty("status").GetProperty("refreshFailed").GetBoolean();
    }

    [Fact]
    public async Task Codex_CatalogKeepsOneAuthenticationGenerationAcrossPages()
    {
        var token = TestContext.Current.CancellationToken;
        var scope = new TestCodexAuthenticationScopeStore();
        var secondPageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSecondPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new StubCodexAccountService
        {
            ListModels = async (cursor, _, _, cancellationToken) =>
            {
                if (cursor is null)
                    return new([CodexModel("first")], "next");
                Assert.Equal("next", cursor);
                secondPageStarted.TrySetResult();
                await finishSecondPage.Task.WaitAsync(cancellationToken);
                return new([CodexModel("second")], null);
            }
        };
        var worker = new InProcessNativeWorker(service, scope: scope);
        var provider = NativeProviderSnapshot.From(Provider(ProviderTypes.Codex));
        var pendingCatalog = worker.ListModelsAsync(
            new(ProviderTypes.Codex, provider.Id, provider.Revision, Guid.NewGuid()), provider, token);
        try
        {
            await secondPageStarted.Task.WaitAsync(token);
            await Assert.ThrowsAsync<CodexLoginCapacityException>(() => scope.BeginLoginAsync(token));
        }
        finally { finishSecondPage.TrySetResult(); }

        var catalog = await pendingCatalog;
        Assert.Equal(0L, catalog.AuthGeneration);
        Assert.Equal(new[] { "first", "second" }, catalog.Models.Select(model => model.Id));
        var nextAuthentication = await scope.BeginLoginAsync(token);
        await scope.CompleteLoginAsync(nextAuthentication, CodexAuthenticationOutcome.Succeeded);
        Assert.Equal(1L, await scope.ReadGenerationAsync(token));
    }

    [PostgreSqlFact]
    public async Task Codex_VerifiedEmptyCatalogReplacesThePriorModelList()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"codex-empty-{Guid.NewGuid():N}", "Codex catalog"));
        var provider = Provider(ProviderTypes.Codex) with { OwnerUserId = owner.Id };
        var models = new[] { CodexModel("before") };
        var account = new StubCodexAccountService
        {
            ListModels = (_, _, _, _) => Task.FromResult(new CodexAppServerProtocol.ModelListResponse(models, null))
        };
        try
        {
            await using var factory = new CatalogFactory(provider, new StubHandler(_ => Json("{}")), account, owner, connectionString);
            using var client = factory.CreateClient();
            Assert.Contains("before", await RefreshAsync(client), StringComparison.Ordinal);
            models = [];
            Assert.False(RefreshFailed(await RefreshAsync(client)));

            using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
            using var catalog = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("available", catalog.RootElement.GetProperty("availability").GetString());
            Assert.Empty(catalog.RootElement.GetProperty("models").EnumerateArray());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task Codex_ReturnsParsedCapabilitiesWithExplicitlyNullContext()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"codex-catalog-{Guid.NewGuid():N}", "Codex catalog"));
        var provider = Provider(ProviderTypes.Codex) with { OwnerUserId = owner.Id };
        var account = new StubCodexAccountService
        {
            ListModels = (_, limit, includeHidden, _) =>
            {
                Assert.Equal(1000u, limit);
                Assert.False(includeHidden);
                return Task.FromResult(new CodexAppServerProtocol.ModelListResponse(
                    [CodexModel()], null));
            }
        };
        try
        {
            await using var factory = new CatalogFactory(provider, new StubHandler(_ => Json("{}")), account, owner, connectionString);
            using var client = factory.CreateClient();

            using (var passive = await client.GetAsync($"/api/providers/{provider.Id}/models"))
            using (var unknown = JsonDocument.Parse(await passive.Content.ReadAsStringAsync()))
            {
                Assert.Equal("unavailable", unknown.RootElement.GetProperty("availability").GetString());
                Assert.Empty(unknown.RootElement.GetProperty("models").EnumerateArray());
            }
            Assert.Empty(account.Requests);
            Assert.False(RefreshFailed(await RefreshAsync(client)));

            for (var read = 0; read < 2; read++)
            {
                using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("available", body.RootElement.GetProperty("availability").GetString());
                var model = body.RootElement.GetProperty("models")[0];
                Assert.Equal("codex-id", model.GetProperty("id").GetString());
                Assert.Equal("gpt-5-codex", model.GetProperty("name").GetString());
                Assert.Equal("Coding model", model.GetProperty("description").GetString());
                Assert.Equal("GPT-5 Codex", model.GetProperty("displayName").GetString());
                Assert.Equal(JsonValueKind.Null, model.GetProperty("contextMaximum").ValueKind);
                Assert.Equal(["low", "high"], model.GetProperty("supportedReasoningEfforts")
                    .EnumerateArray().Select(value => value.GetString()));
                Assert.Equal("high", model.GetProperty("defaultReasoningEffort").GetString());
                Assert.Equal(["text", "image"], model.GetProperty("inputModalities")
                    .EnumerateArray().Select(value => value.GetString()));
                Assert.True(model.GetProperty("isDefault").GetBoolean());
            }
            Assert.Single(account.Requests);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task Codex_FiltersUntrustedHiddenAndNonTextModelsAcrossPages()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"codex-pages-{Guid.NewGuid():N}", "Codex pages"));
        var provider = Provider(ProviderTypes.Codex) with { OwnerUserId = owner.Id };
        var account = new StubCodexAccountService
        {
            ListModels = (cursor, limit, includeHidden, _) =>
            {
                Assert.False(includeHidden);
                return Task.FromResult(cursor switch
                {
                    null => new CodexAppServerProtocol.ModelListResponse(
                        [CodexModel("visible-text"), CodexModel("hidden-text", hidden: true)], "page-2"),
                    "page-2" => new CodexAppServerProtocol.ModelListResponse(
                        [CodexModel("visible-image", inputModalities: ["image"]),
                         CodexModel("visible-mixed", inputModalities: ["image", "text"])], null),
                    _ => throw new InvalidOperationException("unexpected cursor")
                });
            }
        };
        try
        {
            await using var factory = new CatalogFactory(provider, new StubHandler(_ => Json("{}")), account, owner, connectionString);
            using var client = factory.CreateClient();

            await RefreshAsync(client);
            using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            Assert.Equal("available", body.RootElement.GetProperty("availability").GetString());
            Assert.Equal(["visible-text", "visible-mixed"], body.RootElement.GetProperty("models")
                .EnumerateArray().Select(model => model.GetProperty("id").GetString()));
            Assert.Equal([(null, 1000u, false), ("page-2", 998u, false)], account.Requests);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [Fact]
    public async Task OwnershipMiss_ReturnsNotFoundWithoutProviderDiscovery()
    {
        var foreignProvider = Provider(ProviderTypes.Codex) with { OwnerUserId = Guid.NewGuid() };
        var account = new StubCodexAccountService
        {
            ListModels = (_, _, _, _) => throw new InvalidOperationException("must not be called")
        };
        await using var factory = new CatalogFactory(foreignProvider, new StubHandler(_ => Json("{}")), account);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{foreignProvider.Id}/models");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(account.Requests);
    }

    [Fact]
    public async Task UnsavedFormCatalogFailureSaysWhatToCheck()
    {
        var provider = Provider(ProviderTypes.LlamaCpp);
        await using var factory = new CatalogFactory(
            provider, new StubHandler(_ => Json("not-json")), new StubCodexAccountService(),
            TestApplicationFactory.User with { Role = AccountRoles.Administrator });
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/providers/model-catalog", new
        {
            type = ProviderTypes.LlamaCpp,
            baseUrl = "http://typed.invalid/",
            requestTimeoutSeconds = 2,
            enabled = true,
        });
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("unavailable", body.RootElement.GetProperty("availability").GetString());
        Assert.Equal(
            "No model list could be read from this server. Check the address and the authentication, and that the server is running; you can also type the model's name.",
            body.RootElement.GetProperty("error").GetString());
        Assert.Empty(body.RootElement.GetProperty("models").EnumerateArray());
    }

    [Theory]
    [InlineData(ProviderTypes.LlamaCpp, "not-json")]
    [InlineData(ProviderTypes.Vllm, "{\"data\":[{\"id\":1}]}")]
    public async Task HttpProviders_MalformedCatalogIsBoundedUnavailable(string providerType, string payload)
    {
        var provider = Provider(providerType);
        await using var factory = new CatalogFactory(
            provider, new StubHandler(_ => Json(payload)), new StubCodexAccountService());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("unavailable", body.RootElement.GetProperty("availability").GetString());
        Assert.Equal("Provider model catalog is unavailable.", body.RootElement.GetProperty("error").GetString());
        Assert.Empty(body.RootElement.GetProperty("models").EnumerateArray());
        Assert.DoesNotContain(payload, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpProvider_OversizedCatalogIsUnavailableWithoutRawBody()
    {
        var provider = Provider(ProviderTypes.LlamaCpp);
        var secret = new string('s', OpenAiCompatibleContextService.MaxMetadataResponseBytes + 1);
        await using var factory = new CatalogFactory(
            provider, new StubHandler(_ => Json($"{{\"padding\":\"{secret}\"}}")),
            new StubCodexAccountService());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
        var text = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(text);

        Assert.Equal("unavailable", body.RootElement.GetProperty("availability").GetString());
        Assert.DoesNotContain("ssssssss", text, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task Codex_MalformedOrOversizedCatalogIsUnavailableWithoutProtocolDetail()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"codex-malformed-{Guid.NewGuid():N}", "Codex malformed"));
        var provider = Provider(ProviderTypes.Codex) with { OwnerUserId = owner.Id };
        var account = new StubCodexAccountService
        {
            ListModels = (_, _, _, _) => throw new CodexAppServerProtocolException(
                "sensitive malformed upstream model body")
        };
        try
        {
            await using var factory = new CatalogFactory(provider, new StubHandler(_ => Json("{}")), account, owner, connectionString);
            using var client = factory.CreateClient();

            var view = await RefreshAsync(client);
            Assert.True(RefreshFailed(view));
            using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
            var read = await response.Content.ReadAsStringAsync();
            using var body = JsonDocument.Parse(read);

            Assert.Equal("unavailable", body.RootElement.GetProperty("availability").GetString());
            Assert.DoesNotContain("sensitive", read, StringComparison.Ordinal);
            Assert.DoesNotContain("malformed", read, StringComparison.Ordinal);
            // The panel also lists every shared provider, whose names in this shared schema come from other tests' fixtures.
            Assert.DoesNotContain("sensitive", view, StringComparison.Ordinal);
            Assert.DoesNotContain("malformed upstream", view, StringComparison.Ordinal);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task Codex_InvalidNormalizedModelMetadataIsUnavailable()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"codex-invalid-{Guid.NewGuid():N}", "Codex invalid"));
        var provider = Provider(ProviderTypes.Codex) with { OwnerUserId = owner.Id };
        var account = new StubCodexAccountService
        {
            ListModels = (_, _, _, _) => Task.FromResult(
                new CodexAppServerProtocol.ModelListResponse(
                    [CodexModel(" padded-model-id ")], null))
        };
        try
        {
            await using var factory = new CatalogFactory(provider, new StubHandler(_ => Json("{}")), account, owner, connectionString);
            using var client = factory.CreateClient();

            var view = await RefreshAsync(client);
            Assert.True(RefreshFailed(view));
            using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("unavailable", body.RootElement.GetProperty("availability").GetString());
            Assert.Empty(body.RootElement.GetProperty("models").EnumerateArray());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Codex)]
    public async Task Discovery_UsesConfiguredTimeout(string providerType)
    {
        var provider = Provider(providerType) with { RequestTimeout = TimeSpan.FromMilliseconds(50) };
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Json("{}");
        });
        var account = new StubCodexAccountService
        {
            ListModels = async (_, _, _, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
        };
        await using var factory = new CatalogFactory(provider, handler, account);
        using var client = factory.CreateClient();
        var started = DateTime.UtcNow;

        // HTTP discovery reads live on any read. A native provider's bound applies when it is read live for that provider.
        if (providerType == ProviderTypes.Codex)
        {
            var live = factory.Services.GetRequiredService<CodexWorkerProviderAdapter>();
            Assert.Null((await live.RefreshAsync(provider, TestContext.Current.CancellationToken)).Models);
            Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(3));
            return;
        }
        using var response = await client.GetAsync($"/api/providers/{provider.Id}/models");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal("unavailable", body.RootElement.GetProperty("availability").GetString());
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task HttpDiscovery_PropagatesCallerCancellation()
    {
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Json("{}");
        });
        var provider = Provider(ProviderTypes.LlamaCpp) with { RequestTimeout = TimeSpan.FromMinutes(1) };
        var service = new OpenAiCompatibleContextService(new StubHttpClientFactory(handler));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ListModelsAsync(provider, cancellation.Token));
    }

    private static ProviderConfig Provider(string type) => new(
        Guid.Parse("63831780-c3d5-4583-a394-de896f2798db"),
        ProviderScope.IsNative(type) ? TestApplicationFactory.User.Id : null,
        "Catalog provider",
        type,
        type is ProviderTypes.LlamaCpp or ProviderTypes.Vllm
            ? new Uri("http://provider.invalid/prefix/")
            : null,
        "configured-model",
        TimeSpan.FromSeconds(2),
        true,
        0);

    private static CodexAppServerProtocol.Model CodexModel(
        string id = "codex-id",
        bool hidden = false,
        IReadOnlyList<string>? inputModalities = null,
        bool? isDefault = null) => new(
        id,
        "gpt-5-codex",
        null,
        null,
        null,
        "GPT-5 Codex",
        "Coding model",
        null,
        hidden,
        [new("low", "Low"), new("high", "High")],
        "high",
        inputModalities ?? ["text", "image"],
        true,
        null,
        [],
        [],
        null,
        isDefault ?? id == "codex-id");

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
        }
    };

    private sealed class CatalogFactory(
        ProviderConfig provider,
        HttpMessageHandler handler,
        ICodexAccountService accountService,
        CurrentUser? user = null,
        string? connectionString = null) : HarnessWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = connectionString ?? NoDatabase,
                    ["LlamaCpp:BaseUrl"] = "http://provider.invalid/prefix/",
                    ["LlamaCpp:Model"] = "configured-model",
                    ["LlamaCpp:RequestTimeoutSeconds"] = "2"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<CurrentIdentity>();
                services.RemoveAll<IProviderRegistryReader>();
                NativeAdapters.UseInProcessWorker(services, new InProcessNativeWorker(accountService), durableMetadata: connectionString is not null);
                services.RemoveAll<IRuntimeSettingsAccessor>();
                services.AddSingleton(new CurrentIdentity(user ?? TestApplicationFactory.User));
                services.AddSingleton<IProviderRegistryReader>(new StaticProviderRegistryReader(provider));
                services.AddSingleton<IRuntimeSettingsAccessor>(new StaticRuntimeSettingsAccessor(4096));
                // The static registry above has no credential columns behind it.
                if (connectionString is null) services.AddSingleton<IProviderCredentialSource>(NoProviderCredentials.Instance);
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        }
    }

    private sealed class StaticProviderRegistryReader(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(
            Guid ownerUserId,
            Guid providerId,
            CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(
                provider.VisibleTo(ownerUserId) && providerId == provider.Id ? provider : null);

        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);

        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);
    }

    private sealed class StubCodexAccountService : ICodexAccountService
    {
        internal Func<string?, uint?, bool?, CancellationToken,
            Task<CodexAppServerProtocol.ModelListResponse>> ListModels
        { get; init; } =
            (_, _, _, _) => Task.FromResult(new CodexAppServerProtocol.ModelListResponse([], null));
        internal List<(string? Cursor, uint? Limit, bool? IncludeHidden)> Requests { get; } = [];

        public Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
            string? cursor = null,
            uint? limit = null,
            bool? includeHidden = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add((cursor, limit, includeHidden));
            return ListModels(cursor, limit, includeHidden, cancellationToken);
        }

        public Task<CodexLoginCompletion> CancelLoginAsync(
            string loginId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CodexAccountStatus("chatgpt", "owner@example.test", "plus", true, false));
        public Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<CodexLoginCompletion> PollLoginCompletionAsync(
            string loginId, TimeSpan wait, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;
        internal List<string> Paths { get; } = [];

        internal StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request))) { }

        internal StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) =>
            _response = response;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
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
