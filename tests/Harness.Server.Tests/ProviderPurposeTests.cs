using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// One model server that chats, embeds and reranks, as llama.cpp, vLLM and TensorFold are used: which model and route each
/// purpose reaches, what a person is told when the server does not do it, and how Harness finds the vector's dimensions.
/// </summary>
public sealed class ProviderPurposeTests
{
    private const string All = """["conversations","embeddings","reranking"]""";

    [Theory]
    [InlineData(ProviderTypes.TensorFold, "http://models.invalid:8080/", "")]
    [InlineData(ProviderTypes.TensorFold, "http://models.invalid:8080/v1/", "")]
    [InlineData(ProviderTypes.TensorFold, "http://models.invalid/tf/v1/", "/tf")]
    [InlineData(ProviderTypes.LlamaCpp, "http://models.invalid:8080/", "")]
    [InlineData(ProviderTypes.Vllm, "http://models.invalid/llm/", "/llm")]
    public async Task EachPurposeAsksItsRouteForItsModel(string type, string baseUrl, string root)
    {
        var server = new ModelServer { Width = 768 };
        var provider = Provider(type, baseUrl, 768, "\"embeddingModel\":\"embed-model\",\"rerankingModel\":\"score-model\"");

        var results = await Check(server).CheckAsync(provider, TestContext.Current.CancellationToken);

        Assert.Equal([new("embedding", "embed-model", ProviderPurposeResult.Ready, Dimensions: 768), new("reranking", "score-model", ProviderPurposeResult.Ready)], results);
        Assert.Equal([(root + "/v1/embeddings", "embed-model"), (root + "/v1/rerank", "score-model")], server.Asked.Order());

        // Without a model of its own a purpose uses the main one, and a provider that only chats is asked nothing.
        results = await Check(server).CheckAsync(Provider(type, baseUrl, 768), TestContext.Current.CancellationToken);
        Assert.Equal(["chat-model", "chat-model"], results.Select(result => result.Model));
        var asked = server.Asked.Count;
        Assert.Empty(await Check(server).CheckAsync(provider with { ConfigurationJson = """{"useFor":["conversations"]}""" }, TestContext.Current.CancellationToken));
        Assert.Equal(asked, server.Asked.Count);
    }

    [Theory]
    [InlineData(ProviderTypes.TensorFold, 404, "refused", "has no {0} route, or does not know the model \"chat-model\" (HTTP 404).")]
    [InlineData(ProviderTypes.LlamaCpp, 501, "refused", "must be started with {1}")]
    [InlineData(ProviderTypes.Vllm, 401, "refused", "refused the credential")]
    [InlineData(ProviderTypes.Vllm, 400, "refused", "refused the request")]
    [InlineData(ProviderTypes.TensorFold, 429, "unavailable", "no more requests")]
    [InlineData(ProviderTypes.TensorFold, 503, "unavailable", "may still be loading")]
    [InlineData(ProviderTypes.TensorFold, 200, "refused", "not usable")]
    public async Task AServerThatDoesNotDoItIsSaidPlainlyWithoutRepeatingItsAnswer(string type, int status, string expected, string words)
    {
        var server = new ModelServer { Answer = _ => new HttpResponseMessage((HttpStatusCode)status) { Content = Json("""{"error":"private server text"}""") } };

        var results = await Check(server).CheckAsync(Provider(type, "http://models.invalid/", null), TestContext.Current.CancellationToken);

        Assert.Equal(["embedding", "reranking"], results.Select(result => result.Purpose));
        foreach (var (result, route, flag) in new[] { (results[0], "/v1/embeddings", "--embeddings"), (results[1], "/v1/rerank", "--reranking") })
        {
            Assert.Equal(expected, result.Status);
            Assert.Null(result.Dimensions);
            Assert.Contains(string.Format(System.Globalization.CultureInfo.InvariantCulture, words, route, flag), result.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("private server text", result.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("models.invalid", result.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerIsUnavailableAndTheCallersOwnStopIsNot()
    {
        var gone = await Check(new ModelServer { Answer = _ => throw new HttpRequestException("connection refused") })
            .CheckAsync(Provider(ProviderTypes.TensorFold, "http://models.invalid/", 768), TestContext.Current.CancellationToken);
        Assert.All(gone, result => Assert.Equal(ProviderPurposeResult.Unavailable, result.Status));
        // What it answered before is still known.
        Assert.Equal(768, gone[0].Dimensions);

        var silent = new ModelServer { Hang = true };
        var slow = await Check(silent).CheckAsync(Provider(ProviderTypes.TensorFold, "http://models.invalid/", null)
            with { RequestTimeout = TimeSpan.FromMilliseconds(100) }, TestContext.Current.CancellationToken);
        Assert.All(slow, result => Assert.Contains("within 0.1 s", result.Detail, StringComparison.Ordinal));
        using var stopped = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Check(silent).CheckAsync(Provider(ProviderTypes.TensorFold, "http://models.invalid/", null), stopped.Token));
    }

    [PostgreSqlFact]
    public async Task OneTensorFoldProviderHoldsTheConversationEmbeddingAndRerankingRoles_AndNobodyTypesDimensions()
    {
        await using var app = await App.CreateAsync();
        app.Server.Width = 5;
        var created = await app.CreateAsync("tensorfold", new { baseUrl = "http://models.invalid/v1", useFor = new[] { "conversations", "embeddings", "reranking" }, embeddingModel = "embed-model" });
        Assert.Equal(5, created.GetProperty("embeddingDimensions").GetInt32());
        Assert.False(created.GetProperty("configuration").TryGetProperty("embeddingDimensions", out _));
        var id = created.GetProperty("id").GetGuid();

        foreach (var role in new[] { "api/admin/providers/default-chat", "api/providers/default-embedding", "api/providers/default-reranking" })
            await app.ExpectAsync(HttpStatusCode.NoContent, app.Client.PutAsync($"/{role}/{id}", null));
        var stored = await app.SharedAsync(id);
        Assert.True(stored.GetProperty("isDefaultChat").GetBoolean() && stored.GetProperty("isDefaultEmbedding").GetBoolean() && stored.GetProperty("isDefaultReranking").GetBoolean());
        var registry = app.Services.GetRequiredService<IProviderRegistryReader>();
        Assert.Equal("chat-model", (await registry.GetAsync(app.Owner, id, default))!.Model);
        Assert.Equal("embed-model", (await registry.GetDefaultEmbeddingAsync(app.Owner, default))!.Model);
        Assert.Equal("chat-model", (await registry.GetDefaultRerankingAsync(app.Owner, default))!.Model);

        using (var status = JsonDocument.Parse(await app.Client.GetStringAsync($"/api/providers/{id}/status")))
            Assert.Equal([("embedding", "ready"), ("reranking", "ready")], status.RootElement.GetProperty("purposes").EnumerateArray()
                .Select(item => (item.GetProperty("purpose").GetString(), item.GetProperty("status").GetString())));

        // A purpose it holds a role for cannot be unticked, and the refusal names the role.
        foreach (var (left, role) in new[] { (new[] { "conversations", "embeddings" }, "reranking"), (["conversations", "reranking"], "embedding"), (["embeddings", "reranking"], "new conversations") })
        {
            using var refused = await app.PutAsync(id, new { baseUrl = "http://models.invalid/v1", useFor = left });
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains(role, await refused.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [PostgreSqlFact]
    public async Task AServerThatCannotBeAskedAtSaveIsAskedLater_AndTheEmbeddingDefaultSaysWhyItFails()
    {
        await using var app = await App.CreateAsync();
        app.Server.Answer = _ => throw new HttpRequestException("connection refused");
        var created = await app.CreateAsync("llama.cpp", new { baseUrl = "http://models.invalid", useFor = new[] { "embeddings" } });
        Assert.Equal(JsonValueKind.Null, created.GetProperty("embeddingDimensions").ValueKind);
        var id = created.GetProperty("id").GetGuid();
        // Only the health route was tried: a server that is off costs the save no second wait.
        Assert.DoesNotContain(app.Server.Paths, path => path.EndsWith("/embeddings", StringComparison.Ordinal));
        using (var refused = await app.Client.PutAsync($"/api/providers/default-embedding/{id}", null))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("could not be reached at /v1/embeddings", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        app.Server.Answer = null;
        app.Server.Width = 4;
        await app.Client.GetStringAsync($"/api/providers/{id}/status");
        Assert.Equal(4, (await app.SharedAsync(id)).GetProperty("embeddingDimensions").GetInt32());
        await app.ExpectAsync(HttpStatusCode.NoContent, app.Client.PutAsync($"/api/providers/default-embedding/{id}", null));

        // Known dimensions are enough while the server is away; one that answers that it makes no embeddings is refused.
        var other = (await app.CreateAsync("tensorfold", new { baseUrl = "http://other.invalid", useFor = new[] { "conversations", "embeddings" } })).GetProperty("id").GetGuid();
        app.Server.Answer = request => request.RequestUri!.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;
        using (var refused = await app.Client.PutAsync($"/api/providers/default-embedding/{other}", null))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("has no /v1/embeddings route", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        app.Server.Answer = _ => throw new HttpRequestException("connection refused");
        await app.ExpectAsync(HttpStatusCode.NoContent, app.Client.PutAsync($"/api/providers/default-embedding/{other}", null));
    }

    // Vectors of an unchanged provider are never made again: neither the upgrade nor a save that changes nothing about its
    // embeddings changes their fingerprint, whether the stored configuration still holds typed dimensions or not.
    [PostgreSqlFact]
    public async Task OnlyAnotherAddressOrEmbeddingModelOrAnswerChangesTheVectorsIdentity()
    {
        await using var app = await App.CreateAsync();
        var id = Guid.NewGuid();
        await ExecuteAsync(app.ConnectionString, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions, configuration)
            VALUES (@id, NULL, 'Vectors', 'llama.cpp', 'http://models.invalid/', 'embed-model', 30, TRUE, 50, 3,
                '{"baseUrl": "http://models.invalid/", "useFor": ["embeddings"], "embeddingDimensions": 3}');
            """, ("id", id));
        Task<string> FingerprintAsync() => ScalarAsync<string>(app.ConnectionString,
            "SELECT encode(harness_embedding_profile_fingerprint(p), 'hex') FROM providers p WHERE id=@id", ("id", id));
        var before = await FingerprintAsync();
        app.Server.Width = 3;

        // A form that knows no dimensions, an API client that still sends them, and one more purpose with models of its own.
        foreach (var configuration in new object[]
        {
            new { baseUrl = "http://models.invalid", useFor = new[] { "embeddings" } },
            new { baseUrl = "http://models.invalid", embeddingDimensions = 3, useFor = "embeddings" },
            new { baseUrl = "http://models.invalid", useFor = new[] { "conversations", "embeddings", "reranking" }, rerankingModel = "score-model" }
        })
        {
            using var saved = await app.PutAsync(id, configuration, "embed-model");
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
            Assert.Equal(before, await FingerprintAsync());
        }
        Assert.Empty(app.Server.Paths);
        // Another main model leaves them alone too, while the embedding model stays.
        using (var saved = await app.PutAsync(id, new { baseUrl = "http://models.invalid", useFor = new[] { "conversations", "embeddings" }, embeddingModel = "embed-model" }, "chat-model"))
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.Equal(before, await FingerprintAsync());

        // Another model behind the same name: noted with the width before, and a new identity instead of mixed vectors.
        app.Server.Width = 6;
        await app.Client.GetStringAsync($"/api/providers/{id}/status");
        var changed = await app.SharedAsync(id);
        Assert.Equal((6, 3), (changed.GetProperty("embeddingDimensions").GetInt32(), changed.GetProperty("embeddingPreviousDimensions").GetInt32()));
        Assert.Equal(JsonValueKind.String, changed.GetProperty("embeddingSpaceChangedAt").ValueKind);
        var afterSwap = await FingerprintAsync();
        Assert.NotEqual(before, afterSwap);

        // A person who chooses another embedding model knows why it changed.
        app.Server.Width = 7;
        using (var saved = await app.PutAsync(id, new { baseUrl = "http://models.invalid", useFor = new[] { "conversations", "embeddings" }, embeddingModel = "embed-model-2" }, "chat-model"))
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        changed = await app.SharedAsync(id);
        Assert.Equal(7, changed.GetProperty("embeddingDimensions").GetInt32());
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("embeddingPreviousDimensions").ValueKind);
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("embeddingSpaceChangedAt").ValueKind);
        Assert.NotEqual(afterSwap, await FingerprintAsync());
    }

    private static ProviderConfig Provider(string type, string baseUrl, int? dimensions, string? models = null) => new(Guid.NewGuid(), null, "Everything", type,
        new Uri(baseUrl), "chat-model", TimeSpan.FromSeconds(30), true, 0, dimensions,
        "{\"baseUrl\":\"" + baseUrl + "\",\"useFor\":" + All + (models is null ? "" : "," + models) + "}");

    private static ProviderPurposeCheck Check(ModelServer server)
    {
        var context = new OpenAiCompatibleContextService(server);
        var status = new ProviderStatusProbe(server);
        var chat = new OpenAiChatTransport(server);
        var embeddings = new OpenAiEmbeddingTransport(server);
        var rerank = new LlamaCppRerankTransport(server);
        return new("not used: nothing is stored", new ProviderAdapterCatalog([new LlamaCppProviderAdapter(context, status, chat, embeddings, rerank),
            new VllmProviderAdapter(context, status, chat, embeddings, rerank),
            new TensorFoldProviderAdapter(new TensorFoldContextService(context, new(server)), status, chat, embeddings, rerank)]),
            new MemoryIndexWakeSignal(), NullLogger<ProviderPurposeCheck>.Instance);
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private sealed class ModelServer : HttpMessageHandler, IHttpClientFactory
    {
        internal int Width { get; set; } = 3;
        internal bool Hang { get; init; }
        // Null, or a null answer, leaves the answer to the server below.
        internal Func<HttpRequestMessage, HttpResponseMessage?>? Answer { get; set; }
        internal List<string> Paths { get; } = [];
        internal List<(string Path, string Model)> Asked { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Paths) Paths.Add(path);
            if (Hang) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Answer?.Invoke(request) is { } answer) return answer;
            if (path.EndsWith("/health", StringComparison.Ordinal)) return new(HttpStatusCode.OK) { Content = Json("""{"status":"ok"}""") };
            if (request.Method != HttpMethod.Post || !path.EndsWith("/v1/embeddings", StringComparison.Ordinal) && !path.EndsWith("/v1/rerank", StringComparison.Ordinal))
                return new(HttpStatusCode.NotFound);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            lock (Paths) Asked.Add((path, body.RootElement.GetProperty("model").GetString()!));
            return new(HttpStatusCode.OK)
            {
                Content = Json(path.EndsWith("/v1/embeddings", StringComparison.Ordinal)
                    ? JsonSerializer.Serialize(new { data = new[] { new { index = 0, embedding = Enumerable.Repeat(0.5, Width) } } })
                    : JsonSerializer.Serialize(new { results = body.RootElement.GetProperty("documents").EnumerateArray().Select((_, index) => new { index, relevance_score = 0.5 }) }))
            };
        }
    }

    // The application over a database of its own, whose model server is the stand-in.
    private sealed class App : IAsyncDisposable
    {
        private readonly PrivatePostgresSchema _schema = new();
        private DatabaseApplicationFactory _factory = null!;

        internal ModelServer Server { get; } = new();
        internal HttpClient Client { get; private set; } = null!;
        internal Guid Owner { get; private set; }
        internal string ConnectionString => _schema.ConnectionString;
        internal IServiceProvider Services => _factory.Services;

        internal static async Task<App> CreateAsync()
        {
            var app = new App();
            await app._schema.InitializeAsync();
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(app.ConnectionString, $"purposes-{Guid.NewGuid():N}", "Purposes"));
            app.Owner = owner.Id;
            app._factory = new DatabaseApplicationFactory(app.ConnectionString, owner with { Role = AccountRoles.Administrator }, configureServices: services =>
            {
                foreach (var name in ProviderHttp.ClientNames) services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => app.Server);
            });
            app.Client = app._factory.CreateClient();
            return app;
        }

        internal async Task<JsonElement> CreateAsync(string type, object configuration)
        {
            using var response = await Client.PostAsJsonAsync("/api/providers", Body($"Provider {Guid.NewGuid():N}", type, "chat-model", configuration));
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Created, text);
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        internal async Task<HttpResponseMessage> PutAsync(Guid id, object configuration, string model = "chat-model")
        {
            var stored = await SharedAsync(id);
            return await Client.PutAsJsonAsync($"/api/providers/{id}", Body(stored.GetProperty("name").GetString()!, stored.GetProperty("type").GetString()!, model, configuration));
        }

        internal async Task<JsonElement> SharedAsync(Guid id) => JsonSerializer.Deserialize<JsonElement>(await Client.GetStringAsync("/api/admin/providers"))
            .GetProperty("providers").EnumerateArray().Single(provider => provider.GetProperty("id").GetGuid() == id);

        internal async Task ExpectAsync(HttpStatusCode expected, Task<HttpResponseMessage> request)
        {
            using var response = await request;
            Assert.True(expected == response.StatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }

        private static object Body(string name, string type, string model, object configuration) =>
            new { name, type, model, requestTimeoutSeconds = 30, enabled = true, displayOrder = 50, configuration };

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _factory.DisposeAsync();
            await _schema.DisposeAsync();
        }
    }
}
