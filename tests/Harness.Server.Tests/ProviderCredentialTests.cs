using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>For application factories that replace the provider registry with an in-memory one (no database).</summary>
internal sealed class NoProviderCredentials : IProviderCredentialSource
{
    internal static readonly NoProviderCredentials Instance = new();
    public ValueTask<ProviderCredentialBinding?> ResolveAsync(Guid providerId, CancellationToken cancellationToken) => ValueTask.FromResult<ProviderCredentialBinding?>(null);
}

// Provider credentials (docs/providers.md#credentials): applied by the production client pipeline to every
// provider transport, only for the provider's own origin, never across a redirect to another origin, never logged.
public sealed class ProviderCredentialTests
{
    private const string Password = "pa55-Secret-Value";
    private const string Token = "tok-Secret-Value-123";
    private const string HeaderValue = "hdr-Secret-Value-456";
    private static readonly Uri Base = new("http://provider.test:8000/");

    private sealed record Sent(string Method, Uri Uri, string? Authorization, string? ApiKey, bool HasContent);

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal readonly List<Sent> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(new(request.Method.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
                    request.Headers.TryGetValues("X-Api-Key", out var values) ? string.Join(",", values) : null, request.Content is not null));
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private sealed class Source(Dictionary<Guid, ProviderCredentialBinding> bindings) : IProviderCredentialSource
    {
        public ValueTask<ProviderCredentialBinding?> ResolveAsync(Guid providerId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(bindings.TryGetValue(providerId, out var binding) ? binding : null);
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        internal readonly List<string> Lines = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            lock (Lines) Lines.Add(state.ToString() ?? "");
            return null;
        }
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception) + " " + exception);
        }
    }

    // The production registration (ProviderHttp.AddProviderHttpClients) with only the network replaced.
    private static ServiceProvider Pipeline(Stub stub, Dictionary<Guid, ProviderCredentialBinding> bindings, Logs? logs = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            if (logs is not null) builder.AddProvider(logs);
        });
        services.AddSingleton<IProviderCredentialSource>(new Source(bindings));
        services.AddProviderHttpClients();
        foreach (var name in ProviderHttp.ClientNames)
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => stub);
        return services.BuildServiceProvider();
    }

    private static ProviderConfig Provider(string type, Uri? baseUrl = null, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), null, "Remote", type, baseUrl ?? Base, "model", TimeSpan.FromSeconds(5), true, 0,
            type == ProviderTypes.Vllm || type == ProviderTypes.LlamaCpp ? 8 : null);

    private static ProviderCredential Credential(string kind) => kind switch
    {
        ProviderCredentialKinds.Basic => ProviderCredential.Basic("friend", Password),
        ProviderCredentialKinds.Bearer => ProviderCredential.Bearer(Token),
        _ => ProviderCredential.StaticHeaders(new Dictionary<string, string> { ["X-Api-Key"] = HeaderValue })
    };

    private static void AssertCarries(string kind, Sent sent)
    {
        switch (kind)
        {
            case ProviderCredentialKinds.Basic:
                Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("friend:" + Password)), sent.Authorization);
                break;
            case ProviderCredentialKinds.Bearer:
                Assert.Equal("Bearer " + Token, sent.Authorization);
                break;
            default:
                Assert.Equal(HeaderValue, sent.ApiKey);
                Assert.Null(sent.Authorization);
                break;
        }
    }

    private static void AssertBare(Sent sent)
    {
        Assert.Null(sent.Authorization);
        Assert.Null(sent.ApiKey);
    }

    private static async Task Attempt(Func<Task> call)
    {
        try { await call(); }
        catch (Exception exception) when (exception is not (Xunit.Sdk.XunitException or OperationCanceledException)) { }
    }

    // Every provider transport, each driven against a server that refuses everything: whatever it sends must carry
    // the credential. On the original code no request named its provider, so none carried one.
    [Theory]
    [InlineData(ProviderCredentialKinds.Basic)]
    [InlineData(ProviderCredentialKinds.Bearer)]
    [InlineData(ProviderCredentialKinds.Headers)]
    public async Task EveryProviderTransportSendsTheCredential(string kind)
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var vllm = Provider(ProviderTypes.Vllm);
        var llama = Provider(ProviderTypes.LlamaCpp);
        // Discovery caches per provider, so its own entry is not answered from the chat call's.
        var discovery = Provider(ProviderTypes.LlamaCpp);
        var tensorFold = Provider(ProviderTypes.TensorFold, new Uri(Base, "v1/"));
        var stt = Provider(ProviderTypes.OpenAiSpeechToText);
        var tts = Provider(ProviderTypes.OpenAiTextToSpeech);
        var images = Provider(ProviderTypes.Automatic1111);
        var bindings = new[] { vllm, llama, discovery, tensorFold, stt, tts, images }
            .ToDictionary(provider => provider.Id, _ => new ProviderCredentialBinding(Credential(kind), ProviderHttp.Origin(Base)));
        await using var services = Pipeline(stub, bindings);
        var factory = services.GetRequiredService<IHttpClientFactory>();
        var thinking = new ThinkingControlDiscovery(factory);
        var context = new OpenAiCompatibleContextService(factory, thinking);
        var chat = new OpenAiChatTransport(factory, thinking);
        var messages = new[] { HarnessMessage.User("hello") };

        var transports = new (string Name, Func<Task> Call)[]
        {
            ("chat stream", () => chat.CompleteStreamingWithToolsAsync(vllm, "vLLM", messages, 16, "auto", [],
                _ => ValueTask.CompletedTask, _ => ValueTask.CompletedTask, _ => ValueTask.CompletedTask, _ => { }, CancellationToken.None)),
            ("chat", () => chat.CompleteNonStreamingAsync(llama, "llama.cpp", messages, 16, null, 4096, CancellationToken.None)),
            ("thinking discovery", () => thinking.ResolveProfileAsync(discovery, CancellationToken.None)),
            ("llama metadata", () => context.GetMetadataAsync(llama, CancellationToken.None)),
            ("count", () => context.CountPromptTokensAsync(llama, messages, CancellationToken.None)),
            ("tensorfold models", () => new TensorFoldContextService(context, thinking).ListModelsAsync(tensorFold, CancellationToken.None)),
            ("tensorfold stats", () => new TensorFoldServerStatsReader(factory, Microsoft.Extensions.Logging.Abstractions.NullLogger<TensorFoldServerStatsReader>.Instance)
                .ReadAsync(tensorFold, CancellationToken.None)),
            ("status", () => new ProviderStatusProbe(factory).GetStatusAsync(vllm, CancellationToken.None)),
            ("embeddings", () => new OpenAiEmbeddingTransport(factory).EmbedAsync(llama, "text", 8, CancellationToken.None)),
            ("embedding chunks", () => new OpenAiEmbeddingTransport(factory).EmbedChunksAsync(llama, "text", text => text, 8, CancellationToken.None)),
            ("speech to text", () => new OpenAiSpeechTransport(factory).TranscribeAsync(stt,
                new ProviderSpeechToTextRequest(new MemoryStream([1, 2, 3]), "audio/wav"), CancellationToken.None)),
            ("text to speech", () => new OpenAiSpeechTransport(factory).SynthesizeAsync(tts,
                new ProviderTextToSpeechRequest("hello"), "alloy", new MemoryStream(), CancellationToken.None)),
            ("speech to text health", () => new OpenAiSpeechTransport(factory).GetHealthAsync(stt, CancellationToken.None)),
            ("text to speech health", () => new OpenAiSpeechTransport(factory).GetHealthAsync(tts, CancellationToken.None)),
            ("images", () => new Automatic1111Transport(factory).ListModelsAsync(images, CancellationToken.None)),
        };
        foreach (var (name, call) in transports)
        {
            int before;
            lock (stub.Requests) before = stub.Requests.Count;
            await Attempt(call);
            Sent[] sent;
            lock (stub.Requests) sent = stub.Requests.Skip(before).ToArray();
            Assert.True(sent.Length > 0, $"{name} sent no request.");
            foreach (var request in sent) AssertCarries(kind, request);
        }
    }

    [Theory]
    [InlineData(ProviderCredentialKinds.Basic)]
    [InlineData(ProviderCredentialKinds.Bearer)]
    [InlineData(ProviderCredentialKinds.Headers)]
    public async Task CredentialGoesOnlyToItsProvidersCurrentOrigin(string kind)
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var id = Guid.NewGuid();
        await using var services = Pipeline(stub, new() { [id] = new(Credential(kind), ProviderHttp.Origin(Base)) });
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(OpenAiChatTransport.HttpClientName);

        using (var own = ProviderHttp.Request(id, HttpMethod.Get, new Uri(Base, "v1/models"))) (await client.SendAsync(own)).Dispose();
        // A run snapshot that still names an earlier base URL, an untagged request, another provider.
        using (var stale = ProviderHttp.Request(id, HttpMethod.Get, new Uri("http://old.test:8000/v1/models"))) (await client.SendAsync(stale)).Dispose();
        using (var untagged = new HttpRequestMessage(HttpMethod.Get, new Uri(Base, "v1/models"))) (await client.SendAsync(untagged)).Dispose();
        using (var other = ProviderHttp.Request(Guid.NewGuid(), HttpMethod.Get, new Uri(Base, "v1/models"))) (await client.SendAsync(other)).Dispose();

        AssertCarries(kind, stub.Requests[0]);
        foreach (var bare in stub.Requests.Skip(1)) AssertBare(bare);
    }

    [Theory]
    [InlineData(ProviderCredentialKinds.Basic)]
    [InlineData(ProviderCredentialKinds.Bearer)]
    [InlineData(ProviderCredentialKinds.Headers)]
    public async Task RedirectToAnotherOriginIsRefusedWithoutSendingTheCredential(string kind)
    {
        var stub = new Stub(request => request.RequestUri!.Host == "provider.test"
            ? Redirect(HttpStatusCode.Found, "http://elsewhere.test/collect")
            : new HttpResponseMessage(HttpStatusCode.OK));
        var id = Guid.NewGuid();
        await using var services = Pipeline(stub, new() { [id] = new(Credential(kind), ProviderHttp.Origin(Base)) });
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(OpenAiCompatibleContextService.HttpClientName);
        using var request = ProviderHttp.Request(id, HttpMethod.Get, new Uri(Base, "v1/models"));

        var refused = await Assert.ThrowsAsync<ProviderRedirectRefusedException>(() => client.SendAsync(request));

        Assert.Contains("http://elsewhere.test", refused.Message);
        Assert.DoesNotContain(Password, refused.Message);
        Assert.DoesNotContain(Token, refused.Message);
        Assert.DoesNotContain(HeaderValue, refused.Message);
        var only = Assert.Single(stub.Requests);
        Assert.Equal("provider.test", only.Uri.Host);
    }

    [Fact]
    public async Task SameOriginRedirectKeepsTheCredentialAndPlatformRedirectRulesHold()
    {
        var stub = new Stub(request => request.RequestUri!.Host != "provider.test" ? new HttpResponseMessage(HttpStatusCode.OK)
            : request.RequestUri.AbsolutePath switch
            {
                "/v1/models" => Redirect(HttpStatusCode.TemporaryRedirect, "/api/v1/models"),
                "/v1/tokenize" => Redirect(HttpStatusCode.Found, "/api/v1/tokenize"),
                "/bare" => Redirect(HttpStatusCode.MovedPermanently, "http://elsewhere.test/bare"),
                "/secure" => Redirect(HttpStatusCode.Found, "http://provider.test:8000/insecure"),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
            });
        var id = Guid.NewGuid();
        await using var services = Pipeline(stub, new() { [id] = new(Credential(ProviderCredentialKinds.Bearer), ProviderHttp.Origin(Base)) });
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(OpenAiChatTransport.HttpClientName);

        using (var models = ProviderHttp.Request(id, HttpMethod.Get, new Uri(Base, "v1/models")))
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(models)).StatusCode);
        Assert.Equal("/api/v1/models", stub.Requests[1].Uri.AbsolutePath);
        AssertCarries(ProviderCredentialKinds.Bearer, stub.Requests[1]);

        // 302 turns POST into GET without content, as the platform handler does.
        using (var post = ProviderHttp.Request(id, HttpMethod.Post, new Uri(Base, "v1/tokenize")))
        {
            post.Content = new ByteArrayContent([1]);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(post)).StatusCode);
        }
        Assert.Equal(("GET", false), (stub.Requests[3].Method, stub.Requests[3].HasContent));
        AssertCarries(ProviderCredentialKinds.Bearer, stub.Requests[3]);

        // Without a credential a cross-origin redirect is still followed; https never downgrades to http.
        using (var bare = new HttpRequestMessage(HttpMethod.Get, new Uri(Base, "bare")))
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(bare)).StatusCode);
        Assert.Equal("elsewhere.test", stub.Requests[5].Uri.Host);
        AssertBare(stub.Requests[5]);
        using (var secure = new HttpRequestMessage(HttpMethod.Get, new Uri("https://provider.test/secure")))
            Assert.Equal(HttpStatusCode.Found, (await client.SendAsync(secure)).StatusCode);
    }

    [Theory]
    [InlineData(ProviderCredentialKinds.Basic)]
    [InlineData(ProviderCredentialKinds.Bearer)]
    [InlineData(ProviderCredentialKinds.Headers)]
    public async Task ProviderClientLogsNeverContainTheCredential(string kind)
    {
        var logs = new Logs();
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var id = Guid.NewGuid();
        await using var services = Pipeline(stub, new() { [id] = new(Credential(kind), ProviderHttp.Origin(Base)) }, logs);
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(OpenAiChatTransport.HttpClientName);
        using var request = ProviderHttp.Request(id, HttpMethod.Get, new Uri(Base, "v1/models"));
        (await client.SendAsync(request)).Dispose();

        AssertCarries(kind, Assert.Single(stub.Requests));
        Assert.NotEmpty(logs.Lines);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("friend:" + Password));
        foreach (var line in logs.Lines)
            foreach (var secret in new[] { Password, Token, HeaderValue, basic })
                Assert.DoesNotContain(secret, line);
    }

    [Fact]
    public void ValidationFollowsTheMcpHeaderRulesAndEachKindsFields()
    {
        static void Refused(ProviderCredentialInput input) =>
            Assert.Equal(400, Assert.Throws<ProviderCredentialRequestException>(() => ProviderCredential.FromInput(input)).Status);
        static ProviderCredentialInput Headers(string name, string value) =>
            new("replace", ProviderCredentialKinds.Headers, null, null, null, new Dictionary<string, string> { [name] = value });

        Assert.Equal("friend", ProviderCredential.FromInput(new("replace", "basic", "friend", "p w:d", null, null)).Username);
        Refused(new("replace", "basic", "fri:end", "x", null, null));
        Refused(new("replace", "basic", "friend", null, null, null));
        Refused(new("replace", "basic", "friend", "line\nbreak", null, null));
        Refused(new("replace", "basic", "friend", "x", Token, null));
        Refused(new("replace", "bearer", null, null, "has space", null));
        Refused(new("replace", "bearer", null, null, null, null));
        Refused(new("replace", "none", null, null, null, null));
        Refused(new("replace", "headers", null, null, null, new Dictionary<string, string>()));
        Assert.Equal(ProviderCredentialKinds.Headers, ProviderCredential.FromInput(Headers("Authorization", "Token abc")).Kind);
        foreach (var name in new[] { "Host", "Connection", "Transfer-Encoding", "Content-Type", "Proxy-Authorization", "Content-Language", "bad name" })
            Refused(Headers(name, "x"));
        Refused(Headers("X-Key", " padded"));
        Refused(Headers("X-Key", new string('a', CredentialHeaders.MaxValueLength + 1)));
        Refused(new("replace", "headers", null, null, null,
            Enumerable.Range(0, CredentialHeaders.MaxHeaders + 1).ToDictionary(index => $"X-{index}", _ => "v")));
        Refused(new("replace", "headers", null, null, null, new Dictionary<string, string> { ["X-A"] = "1", ["x-a"] = "2" }));
        // JSON null is a value the API's binder lets through: refused (400), for MCP servers too, never a fault (500).
        Refused(Headers("X-Key", null!));
        Assert.NotNull(McpStaticCredential.ValidateHeaders(new Dictionary<string, string> { ["X-Key"] = null! }));
    }

    [Fact]
    public void StoredCredentialIsEncryptedBoundToItsProviderAndWriteOnly()
    {
        var store = Store(new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
        var id = Guid.NewGuid();
        var change = store.Prepare(id, new("replace", "basic", "friend", Password, null, null), true, "none", null, Base)!;

        Assert.Equal(ProviderCredentialKinds.Basic, change.Kind);
        Assert.Equal(-1, change.Ciphertext!.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Password)));
        Assert.Equal(-1, change.Ciphertext.AsSpan().IndexOf(Encoding.UTF8.GetBytes("friend")));
        Assert.Equal(new ProviderCredentialSummary(true, "basic", "friend"), store.Summarize(id, "basic", change.Ciphertext));
        // Bound to the provider id (and kind): another provider's row cannot use it.
        Assert.Equal(new ProviderCredentialSummary(true, "basic", null), store.Summarize(Guid.NewGuid(), "basic", change.Ciphertext));
        Assert.Equal(ProviderCredentialSummary.None, store.Summarize(id, "none", null));

        var bearer = store.Prepare(id, new("replace", "bearer", null, null, Token, null), true, "basic", Base, Base)!;
        Assert.Equal(new ProviderCredentialSummary(true, "bearer", null), store.Summarize(id, "bearer", bearer.Ciphertext));
        Assert.DoesNotContain(Token, new ProviderCredentialInput("replace", "bearer", null, null, Token, null).ToString());
        Assert.DoesNotContain(Password, ProviderCredential.Basic("friend", Password).ToString());
    }

    [Fact]
    public void ChangesFollowTheWriteOnlyContract()
    {
        var store = Store(new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
        var id = Guid.NewGuid();
        static int Status(Action action) => Assert.Throws<ProviderCredentialRequestException>(action).Status;

        Assert.Null(store.Prepare(id, null, true, "basic", Base, new Uri(Base, "other/")));
        Assert.Null(store.Prepare(id, new("keep", null, null, null, null, null), true, "none", Base, new Uri("https://new.test/")));
        Assert.Same(ProviderCredentialChange.Remove, store.Prepare(id, new("remove", null, null, null, null, null), true, "bearer", Base, Base));
        Assert.Null(store.Prepare(id, new("remove", null, null, null, null, null), true, "none", Base, Base));
        // A stored credential is never kept for another origin: it is entered again or removed.
        Assert.Equal(400, Status(() => store.Prepare(id, new("keep", null, null, null, null, null), true, "basic", Base,
            new Uri("https://new.test/"))));
        Assert.Equal(400, Status(() => store.Prepare(id, new("keep", "basic", null, null, null, null), true, "basic", Base, Base)));
        Assert.Equal(400, Status(() => store.Prepare(id, new("remove", null, null, null, Token, null), true, "basic", Base, Base)));
        Assert.Equal(400, Status(() => store.Prepare(id, new("rotate", null, null, null, null, null), true, "basic", Base, Base)));
        Assert.Equal(400, Status(() => store.Prepare(id, new("replace", "bearer", null, null, Token, null), false, "none", null, null)));
        Assert.Null(store.Prepare(id, new("keep", null, null, null, null, null), false, "none", null, null));
    }

    [Fact]
    public void MissingCredentialKeyIsServiceUnavailable()
    {
        var store = Store(new CredentialProtector(new ConfigurationBuilder().Build()));
        var refused = Assert.Throws<ProviderCredentialRequestException>(() =>
            store.Prepare(Guid.NewGuid(), new("replace", "bearer", null, null, Token, null), true, "none", null, Base));
        Assert.Equal((503, "credential_storage_unavailable"), (refused.Status, refused.Code));
        Assert.Contains(CredentialProtector.KeyPathSetting, refused.Message);
        Assert.DoesNotContain(Token, refused.Message);
    }

    [Fact]
    public void HttpBaseUrlsEndingInV1AreRefusedExceptTensorFold()
    {
        foreach (var (type, descriptor) in new[]
        {
            (ProviderTypes.Vllm, VllmProviderAdapter.PluginDescriptor),
            (ProviderTypes.LlamaCpp, LlamaCppProviderAdapter.PluginDescriptor)
        })
            foreach (var url in new[] { "https://api.local.expatiate.net/v1", "https://api.local.expatiate.net/v1/", "https://host.test/proxy/V1" })
            {
                Assert.False(ProviderConfig.TryNormalize("Remote", type, url, "model", 60, true, 0, null, descriptor, out _, out var error));
                Assert.Equal(ProviderConfiguration.BaseUrlEndsInVersionError, error);
            }
        Assert.True(ProviderConfig.TryNormalize("Remote", ProviderTypes.Vllm, "https://api.local.expatiate.net/", "model", 60, true, 0,
            null, VllmProviderAdapter.PluginDescriptor, out _, out var accepted), accepted);
        Assert.True(ProviderConfig.TryNormalize("Remote", ProviderTypes.Vllm, "https://host.test/v1beta/", "model", 60, true, 0,
            null, VllmProviderAdapter.PluginDescriptor, out _, out accepted), accepted);
        Assert.True(ProviderConfig.TryNormalize("TensorFold", ProviderTypes.TensorFold, "model", 60, true, 0,
            System.Text.Json.JsonSerializer.SerializeToElement(new { baseUrl = "http://192.168.1.50:8888/v1" }),
            TensorFoldProviderAdapter.PluginDescriptor, out _, out accepted), accepted);
    }

    private static ProviderCredentialStore Store(CredentialProtector protector) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=unused.invalid"
        }).Build(), protector);

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }
}
