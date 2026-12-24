using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class Automatic1111ProviderAdapterTests
{
    [Fact]
    public void Txt2ImgOmitsImg2ImgOnlyAndParameterlessInternalScripts()
    {
        var snapshot = SnapshotNode();
        snapshot["settings_parameters"]!["alwayson_scripts"]!["Soft Inpainting"] = JsonNode.Parse("""{"args":[true,1,0.5,4,0,0.5,2]}""");
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var payload = Replay(document.RootElement, new("subject", "exclude"));
        Assert.Null(payload["alwayson_scripts"]!["Soft Inpainting"]);
        Assert.Null(payload["alwayson_scripts"]!["Comments"]);
        Assert.NotNull(snapshot["settings_parameters"]!["alwayson_scripts"]!["Soft Inpainting"]);
        Assert.NotNull(snapshot["settings_parameters"]!["alwayson_scripts"]!["Comments"]);
    }

    [Fact]
    public async Task ValidationErrorsExposeFieldLocationsButNeverEchoInputValues()
    {
        var posts = 0;
        var adapter = Adapter((request, _) =>
        {
            if (request.Method == HttpMethod.Get) return Task.FromResult(Json(SnapshotNode().ToJsonString()));
            posts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"detail":[{"loc":["body","scheduler"],"type":"string_type","msg":"private prompt","input":"private image data"}]}""")
            });
        });
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            adapter.GenerateAsync(Provider(), new("subject", "exclude"), CancellationToken.None));
        Assert.Contains("body.scheduler", error.Message);
        Assert.DoesNotContain("private", error.Message);
        Assert.Equal(1, posts);
    }

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aZ1sAAAAASUVORK5CYII=");

    [Fact]
    public void DescriptorExposesImagePurposeWithoutChatOrSpeech()
    {
        var descriptor = Automatic1111ProviderAdapter.PluginDescriptor;
        Assert.True(descriptor.TypeSupports(ProviderPurpose.ImageGeneration));
        Assert.False(descriptor.TypeSupports(ProviderPurpose.Chat));
        Assert.False(descriptor.TypeSupports(ProviderPurpose.TextToSpeech));
        Assert.True(descriptor.Supports(ProviderCapabilities.ModelCatalog | ProviderCapabilities.Health));
        Assert.Contains(descriptor.ConfigurationFields, field => field.Key == "baseUrl" && field.Required);
    }

    [Fact]
    public async Task GenerationUsesSingleImageAndRequestLocalCheckpointWithoutProviderMutation()
    {
        var calls = 0;
        var adapter = Adapter(async (request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://images.invalid/root/sdapi/v1/txt2img", request.RequestUri!.AbsoluteUri);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = document.RootElement;
            Assert.Equal("A lighthouse", root.GetProperty("prompt").GetString());
            Assert.Equal("fog", root.GetProperty("negative_prompt").GetString());
            Assert.Equal(1024, root.GetProperty("width").GetInt32());
            Assert.Equal(1024, root.GetProperty("height").GetInt32());
            Assert.InRange(root.GetProperty("seed").GetInt64(), 0, uint.MaxValue);
            Assert.Equal(12, root.GetProperty("steps").GetInt32());
            Assert.Equal(5, root.GetProperty("cfg_scale").GetInt32());
            Assert.Equal("Euler", root.GetProperty("sampler_name").GetString());
            Assert.Equal(1, root.GetProperty("batch_size").GetInt32());
            Assert.Equal(1, root.GetProperty("n_iter").GetInt32());
            Assert.True(root.GetProperty("send_images").GetBoolean());
            Assert.True(root.GetProperty("save_images").GetBoolean());
            Assert.False(root.GetProperty("override_settings").GetProperty("return_grid").GetBoolean());
            Assert.True(root.GetProperty("override_settings").GetProperty("sd_vae_overrides_per_model_preferences").GetBoolean());
            Assert.True(root.GetProperty("override_settings_restore_afterwards").GetBoolean());
            Assert.Equal("checkpoint.safetensors", root.GetProperty("override_settings")
                .GetProperty("sd_model_checkpoint").GetString());
            return ImageResponse(info: "{\"seed\":42,\"width\":1024,\"height\":1024}");
        });

        var result = await adapter.GenerateAsync(Provider("""{"width":1024,"height":512,"steps":12,"cfgScale":5,"sampler":"Euler"}"""),
            new("A lighthouse", "fog"), CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal("image/png", result.MediaType);
        Assert.Equal(Png, result.Content);
        Assert.Equal(1024, result.Width);
        Assert.Equal(1024, result.Height);
        Assert.Equal(42, result.Seed);
    }

    [Theory]
    [InlineData("prompt")]
    [InlineData("negative_prompt")]
    public async Task MismatchedPromptEchoWithholdsImageWithoutExposingPrompts(string field)
    {
        var adapter = Adapter((_, _) => Task.FromResult(Json(JsonSerializer.Serialize(new
        {
            images = new[] { Convert.ToBase64String(Png) },
            parameters = new Dictionary<string, string> { [field] = "previous-private-text" }
        }))));
        var error = await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.GenerateAsync(
            Provider(), new("new-private-subject", "new-private-exclusions"), CancellationToken.None));
        Assert.Contains("Image withheld", error.Message);
        Assert.DoesNotContain("private", error.Message);
    }

    [Fact]
    public async Task SuccessiveRequestsUseTheirOwnPromptsAndResponseBytes()
    {
        var counter = 0;
        var adapter = Adapter(async (request, _) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var index = ++counter;
            Assert.Equal($"subject {index}", body.RootElement.GetProperty("prompt").GetString());
            Assert.Equal($"exclude {index}", body.RootElement.GetProperty("negative_prompt").GetString());
            return Json(JsonSerializer.Serialize(new
            {
                images = new[] { Convert.ToBase64String(Png.Concat(new[] { (byte)index }).ToArray()) },
                parameters = new { prompt = $"subject {index}", negative_prompt = $"exclude {index}" }
            }));
        });
        for (var index = 1; index <= 2; index++)
        {
            var image = await adapter.GenerateAsync(Provider(), new($"subject {index}", $"exclude {index}"), CancellationToken.None);
            Assert.Equal(Png.Concat(new[] { (byte)index }).ToArray(), image.Content);
        }
        Assert.Equal(2, counter);
    }

    [Fact]
    public async Task DefaultsDoNotNeedSamplerDiscovery()
    {
        var adapter = Adapter(async (request, _) =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = document.RootElement;
            Assert.Equal(1024, root.GetProperty("width").GetInt32());
            Assert.Equal(1024, root.GetProperty("height").GetInt32());
            Assert.Equal(12, root.GetProperty("steps").GetInt32());
            Assert.Equal(5, root.GetProperty("cfg_scale").GetInt32());
            Assert.InRange(root.GetProperty("seed").GetInt64(), 0, uint.MaxValue);
            Assert.Equal("Euler", root.GetProperty("sampler_name").GetString());
            return ImageResponse();
        });
        var result = await adapter.GenerateAsync(Provider(), new("A lighthouse", "fog"), CancellationToken.None);
        Assert.Null(result.Seed);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"images\":[]}")]
    [InlineData("{\"images\":[\"a\",\"b\"]}")]
    [InlineData("{\"images\":[false]}")]
    [InlineData("{\"images\":[\"not base64\"]}")]
    [InlineData("{\"images\":[\"YWJj\"]}")]
    [InlineData("null")]
    [InlineData("not json")]
    public async Task MalformedOutputFailsExplicitly(string json)
    {
        var adapter = Adapter((_, _) => Task.FromResult(Json(json)));
        await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.GenerateAsync(
            Provider(), new("A lighthouse", "fog"), CancellationToken.None));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"seed\":\"42\"}")]
    [InlineData("{\"seed\":-1}")]
    [InlineData("{\"width\":512}")]
    [InlineData("{\"height\":false}")]
    public async Task MalformedOrInconsistentMetadataFailsExplicitly(string info)
    {
        var adapter = Adapter((_, _) => Task.FromResult(ImageResponse(info: info)));
        await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.GenerateAsync(
            Provider(), new("A lighthouse", "fog"), CancellationToken.None));
    }

    [Theory]
    [InlineData("{\"width\":65}")]
    [InlineData("{\"height\":3000}")]
    [InlineData("{\"steps\":0}")]
    [InlineData("{\"cfgScale\":31}")]
    [InlineData("{\"steps\":\"30\"}")]
    [InlineData("{\"sampler\":false}")]
    public async Task ObsoleteManualConfigurationDoesNotOverrideSnapshot(string configuration)
    {
        var calls = 0;
        var adapter = Adapter((_, _) => { calls++; return Task.FromResult(ImageResponse()); });
        await adapter.GenerateAsync(Provider(configuration), new("A lighthouse", "fog"), CancellationToken.None);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CatalogUsesCheckpointTitlesAndDoesNotRequireHashes()
    {
        var adapter = Adapter((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/sdapi/v1/sd-models", request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            return Task.FromResult(Json("""[{"title":"folder/checkpoint.safetensors","hash":null,"model_name":"other"}]"""));
        }, serveCatalog: false);
        var models = await adapter.ListModelsAsync(Provider(), CancellationToken.None);
        Assert.Equal("last-generation", Assert.Single(models).Id);
        Assert.Equal(ProviderHealthState.Reachable,
            (await adapter.GetHealthAsync(Provider(), CancellationToken.None)).State);
    }

    // Settings shows why an image provider is unavailable: which party failed and what to check, from fixed wording and
    // the HTTP status only (nothing the server sent).
    [Fact]
    public async Task HealthSaysWhyTheServerIsUnavailable()
    {
        static Automatic1111ProviderAdapter Health(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) =>
            Adapter(handler, serveCatalog: false);
        static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("sensitive body") };
        var token = TestContext.Current.CancellationToken;

        var requests = new List<(HttpMethod, string)>();
        Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Reachable), await Health((request, _) =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsoluteUri));
            return Task.FromResult(Json("""[{"title":"checkpoint.safetensors"}]"""));
        }).GetHealthAsync(Provider(), token));
        Assert.Equal([(HttpMethod.Get, "https://images.invalid/root/sdapi/v1/sd-models")], requests);

        foreach (var status in new[] { HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable })
            Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                    $"The server answered GET /sdapi/v1/sd-models with HTTP {(int)status}: it is running but answers with an error. "
                    + "Its model may not be loaded, or it is starting or overloaded; check the server."),
                await Health((_, _) => Task.FromResult(Status(status))).GetHealthAsync(Provider(), token));
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
            Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                    $"The server answered GET /sdapi/v1/sd-models with HTTP {(int)status}. It requires authentication: check the provider's credential in Settings → Providers."),
                await Health((_, _) => Task.FromResult(Status(status))).GetHealthAsync(Provider(), token));
        Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                "The server answered GET /sdapi/v1/sd-models with HTTP 404. The address answers but has no AUTOMATIC1111 API: "
                + "check the Base URL and that the server runs with its API enabled (--api)."),
            await Health((_, _) => Task.FromResult(Status(HttpStatusCode.NotFound))).GetHealthAsync(Provider(), token));
        Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                "The server answered GET /sdapi/v1/sd-models with HTTP 400. Check the Base URL and the server's own log."),
            await Health((_, _) => Task.FromResult(Status(HttpStatusCode.BadRequest))).GetHealthAsync(Provider(), token));
        // Another kind of server at the address.
        Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                "The server answered GET /sdapi/v1/sd-models, but not with an AUTOMATIC1111 checkpoint list. Check that the Base URL is the A1111 server's API root."),
            await Health((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>sensitive</html>") }))
                .GetHealthAsync(Provider(), token));

        foreach (var (error, reason) in new (HttpRequestError, string)[]
                 {
                     (HttpRequestError.NameResolutionError, "its host name did not resolve"),
                     (HttpRequestError.ConnectionError, "the connection was refused or timed out"),
                     (HttpRequestError.SecureConnectionError, "the TLS connection failed; check the https address and the server's certificate"),
                 })
            Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                    $"The server could not be reached: {reason}. Check that it is running and the Base URL in Settings → Providers."),
                await Health((_, _) => throw new HttpRequestException(error, "sensitive images.invalid text")).GetHealthAsync(Provider(), token));
        Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                "The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers. Nothing was sent to the server."),
            await Health((_, _) => throw new ProviderCredentialUnavailableException(
                "The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers.")).GetHealthAsync(Provider(), token));

        // The wait is two seconds, or the provider's own timeout when that is shorter; the caller's cancellation is not a health answer.
        static async Task<HttpResponseMessage> Hang(HttpRequestMessage request, CancellationToken cancellation)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return new(HttpStatusCode.OK);
        }
        Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                "The server did not answer GET /sdapi/v1/sd-models within 0.05 s. It may be starting, overloaded or unreachable at this address."),
            await Health(Hang).GetHealthAsync(Provider() with { RequestTimeout = TimeSpan.FromMilliseconds(50) }, token));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Health(Hang).GetHealthAsync(Provider(), cancelled.Token));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[{}]")]
    [InlineData("[{\"title\":\"\"}]")]
    [InlineData("[{\"title\":\"same\"},{\"title\":\"same\"}]")]
    public async Task CatalogRejectsInvalidContractsAndHealthReportsUnavailable(string json)
    {
        var adapter = Adapter((_, _) => Task.FromResult(Json(json)), serveCatalog: false);
        await Assert.ThrowsAsync<ProviderModelCatalogException>(() => adapter.ListModelsAsync(Provider(), CancellationToken.None));
        Assert.Equal(ProviderHealthState.Unavailable,
            (await adapter.GetHealthAsync(Provider(), CancellationToken.None)).State);
    }

    [Theory]
    [InlineData("missing.safetensors")]
    [InlineData("checkpoint")]
    [InlineData("CHECKPOINT.safetensors")]
    public async Task MissingOrAliasSnapshotCheckpointNeverGenerates(string configuredModel)
    {
        var calls = 0;
        var adapter = Adapter((request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri!.AbsolutePath.EndsWith("/generation/last", StringComparison.Ordinal))
            {
                var snapshot = SnapshotNode();
                snapshot["settings_parameters"]!["override_settings"]!["sd_model_checkpoint"] = configuredModel;
                return Task.FromResult(Json(snapshot.ToJsonString()));
            }
            return Task.FromResult(Json("""[{"title":"checkpoint.safetensors"}]"""));
        }, serveCatalog: false);
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.GenerateAsync(
            Provider() with { Model = configuredModel }, new("A lighthouse", "fog"), CancellationToken.None));
        Assert.Contains("no image was generated", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task EachGenerationChecksFreshCatalogBeforePosting()
    {
        var methods = new List<HttpMethod>();
        var adapter = Adapter((request, _) =>
        {
            methods.Add(request.Method);
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/generation/last", StringComparison.Ordinal)
                ? Json(SnapshotNode().ToJsonString()) : request.Method == HttpMethod.Get
                    ? request.RequestUri.AbsolutePath.EndsWith("/sd-vae", StringComparison.Ordinal)
                        ? Json("""[{"model_name":"vae.safetensors"}]""")
                        : Json("""[{"title":"checkpoint.safetensors"}]""") : ImageResponse());
        }, serveCatalog: false);
        await adapter.GenerateAsync(Provider(), new("A lighthouse", "fog"), CancellationToken.None);
        await adapter.GenerateAsync(Provider(), new("A lighthouse", "fog"), CancellationToken.None);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Get, HttpMethod.Get, HttpMethod.Post, HttpMethod.Get, HttpMethod.Get, HttpMethod.Get, HttpMethod.Post }, methods);
    }

    [Fact]
    public async Task InvalidToolArgumentsDoNotEvenFetchCatalog()
    {
        var calls = 0;
        var adapter = Adapter((_, _) => { calls++; return Task.FromResult(ImageResponse()); }, serveCatalog: false);
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.GenerateAsync(
            Provider(), new("", "fog"), CancellationToken.None));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task CatalogTimeoutPreventsGeneration()
    {
        var calls = 0;
        var adapter = Adapter(async (request, token) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Unreachable");
        }, serveCatalog: false);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.GenerateAsync(
            Provider() with { RequestTimeout = TimeSpan.FromMilliseconds(30) },
            new("A lighthouse", "fog"), CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task FailureIsNotRetriedAndDoesNotExposeProviderBody()
    {
        var calls = 0;
        var adapter = Adapter((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            { Content = new StringContent("private-provider-body") });
        });
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.GenerateAsync(
            Provider(), new("A lighthouse", "fog"), CancellationToken.None));
        Assert.Equal(1, calls);
        Assert.Contains("500", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-provider-body", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationDoesNotCallGlobalInterruptOrRetry()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var adapter = Adapter(async (_, token) =>
        {
            calls++;
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Unreachable");
        });
        var operation = adapter.GenerateAsync(Provider(), new("A lighthouse", "fog"), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ProviderTimeoutIsUnavailableAndNotRetried()
    {
        var calls = 0;
        var adapter = Adapter(async (_, token) =>
        {
            calls++;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Unreachable");
        });
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.GenerateAsync(
            Provider() with { RequestTimeout = TimeSpan.FromMilliseconds(30) },
            new("A lighthouse", "fog"), CancellationToken.None));
        Assert.Equal("Image generation exceeded the provider's 0.03 s request timeout; the server may still finish it. Do not automatically retry.",
            error.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DeclaredResponseLimitIsCheckedBeforeReading()
    {
        var adapter = Adapter((_, _) =>
        {
            var response = ImageResponse();
            response.Content.Headers.ContentLength = Automatic1111Transport.MaxResponseBytes + 1;
            return Task.FromResult(response);
        });
        await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.GenerateAsync(
            Provider(), new("A lighthouse", "fog"), CancellationToken.None));
    }

    [Fact]
    public async Task UndeclaredResponseLimitIsEnforcedWhileReading()
    {
        var adapter = Adapter((_, _) =>
        {
            var bytes = new byte[Automatic1111Transport.MaxResponseBytes + 1];
            Array.Fill(bytes, (byte)' ');
            var stream = new BoundedReadStream(new MemoryStream(bytes), bytes.Length,
                () => new InvalidOperationException("Fixture limit exceeded."));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        });
        await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.GenerateAsync(
            Provider(), new("A lighthouse", "fog"), CancellationToken.None));
    }

    [Fact]
    public async Task DecodedImageLimitRejectsBase64RoundingAllowance()
    {
        var bytes = new byte[ProviderImageGenerationContract.MaxImageBytes + 1];
        Png.CopyTo(bytes, 0);
        var adapter = Adapter((_, _) => Task.FromResult(ImageResponse(bytes)));
        await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.GenerateAsync(
            Provider(), new("A lighthouse", "fog"), CancellationToken.None));
    }

    [Theory]
    [InlineData("/9j/", "image/jpeg")]
    [InlineData("UklGRgAAAABXRUJQ", "image/webp")]
    public void FormatUsesImageBytesRatherThanAssumingPng(string base64, string expected)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { images = new[] { base64 } }));
        var result = Automatic1111Transport.ParseImage(document.RootElement, new("subject", "avoid"));
        Assert.Equal(expected, result.MediaType);
    }

    [Theory]
    [InlineData("{\"images\":[\"/9j/\"],\"images\":[\"/9j/\"]}")]
    [InlineData("{\"images\":[\"\\uD800\"]}")]
    [InlineData("{\"images\":[\"/9j/\"],\"info\":\"\\uDC00\"}")]
    [InlineData("{\"images\":[\"/9j/\"],\"info\":\"{\\\"width\\\":1024,\\\"width\\\":512}\"}")]
    [InlineData("{\"images\":[\"/9j/\"],\"info\":\"{\\\"seed\\\":1,\\\"seed\\\":2}\"}")]
    public void MalformedImageEnvelopeIsContainedBeforeItCanBeSaved(string json)
    {
        using var document = JsonDocument.Parse(json);
        var failure = Assert.Throws<ProviderProtocolException>(() =>
            Automatic1111Transport.ParseImage(document.RootElement, new("subject", "avoid")));
        Assert.True(TextBounds.IsPersistable(failure.Message));
        Assert.DoesNotContain("/9j/", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"parameters\":{\"prompt\":\"subject\",\"prompt\":\"subject\"}}")]
    [InlineData("{\"parameters\":{\"prompt\":\"\\uD800\"}}")]
    public void MalformedPromptEchoIsAContainedProtocolFailure(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<ProviderProtocolException>(() => Automatic1111Transport.ValidatePromptEcho(
            document.RootElement, new("subject", "exclude")));
    }

    [Theory]
    [InlineData("sampler_name")]
    [InlineData("sd_model_checkpoint")]
    public void MalformedSnapshotUnicodeIsAContainedProtocolFailure(string field)
    {
        var json = SnapshotNode().ToJsonString();
        var original = field == "sampler_name" ? "\"sampler_name\":\"Euler\"" : "\"sd_model_checkpoint\":\"checkpoint.safetensors\"";
        Assert.Contains(original, json, StringComparison.Ordinal);
        json = json.Replace(original, "\"" + field + "\":\"\\uD800\"", StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        Assert.Throws<ProviderProtocolException>(() => Replay(
            document.RootElement, new("subject", "exclude")));
    }

    [Theory]
    [InlineData("[{\"title\":\"\\uD800\"}]")]
    [InlineData("[{\"title\":\"one\",\"title\":\"two\"}]")]
    public async Task MalformedCatalogIsContainedWithoutGeneration(string json)
    {
        var calls = 0;
        var transport = new Automatic1111Transport(new StubFactory(new StubHandler((request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(Json(json));
        })));
        await Assert.ThrowsAnyAsync<ProviderProtocolException>(() => transport.ListModelsAsync(Provider(), CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SnapshotReplayPreservesSamplingAndExtensionsButReplacesBothPromptsSeedAndSize()
    {
        var snapshot = SnapshotNode();
        var scripts = snapshot["settings_parameters"]!["alwayson_scripts"]!.AsObject();
        scripts["Tiled Diffusion"] = JsonNode.Parse("""{"args":[true,"MultiDiffusion",true,true,2048,1536,96,96,48,4,"R-ESRGAN 4x+",2,false,10,1,1,64,false,false,false,false]}""");
        scripts["Detail Daemon"] = JsonNode.Parse("""{"args":[true,false,false,"both",0.2,0.8,0.5,0.1,1,0,0,0,true]}""");
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var replay = Replay(document.RootElement, new("new subject", "unwanted features", 832, 1216));
        Assert.Equal("new subject", replay["prompt"]!.GetValue<string>());
        Assert.Equal("unwanted features", replay["negative_prompt"]!.GetValue<string>());
        Assert.Equal("new subject", replay["hr_prompt"]!.GetValue<string>());
        Assert.Equal("unwanted features", replay["hr_negative_prompt"]!.GetValue<string>());
        Assert.Empty(replay["styles"]!.AsArray());
        Assert.Equal(Seed, replay["seed"]!.GetValue<long>());
        Assert.Equal(Subseed, replay["subseed"]!.GetValue<long>());
        foreach (var key in new[] { "width", "hr_resize_x" }) Assert.Equal(832, replay[key]!.GetValue<int>());
        foreach (var key in new[] { "height", "hr_resize_y" }) Assert.Equal(1216, replay[key]!.GetValue<int>());
        Assert.True(replay["enable_hr"]!.GetValue<bool>());
        Assert.Equal(9, replay["hr_second_pass_steps"]!.GetValue<int>());
        Assert.Equal(0.4, replay["denoising_strength"]!.GetValue<double>());
        Assert.True(replay["override_settings"]!["enable_pnginfo"]!.GetValue<bool>());
        Assert.True(replay["override_settings"]!["control_net_no_detectmap"]!.GetValue<bool>());
        Assert.Equal("vae.safetensors", replay["override_settings"]!["sd_vae"]!.GetValue<string>());
        var replayScripts = replay["alwayson_scripts"]!;
        Assert.Equal(Seed, replayScripts["Seed"]!["args"]![0]!.GetValue<long>());
        Assert.Equal(Subseed, replayScripts["Seed"]!["args"]![2]!.GetValue<long>());
        Assert.Equal(12, replayScripts["Sampler"]!["args"]![0]!.GetValue<int>());
        Assert.Equal("Euler", replayScripts["Sampler"]!["args"]![1]!.GetValue<string>());
        Assert.Equal(832, replayScripts["Tiled Diffusion"]!["args"]![4]!.GetValue<int>());
        Assert.Equal(1216, replayScripts["Tiled Diffusion"]!["args"]![5]!.GetValue<int>());
        // An edit is painted on its own canvas: not one of the source's size, nor of an enlarged copy's.
        var editArgs = Replay(document.RootElement, Edit("new subject", "unwanted features"))["alwayson_scripts"]!["Tiled Diffusion"]!["args"]!;
        Assert.False(editArgs[3]!.GetValue<bool>());
        Assert.Equal("None", editArgs[10]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(scripts["Detail Daemon"], replayScripts["Detail Daemon"]));
        Assert.True(JsonNode.DeepEquals(scripts["ControlNet"], replayScripts["ControlNet"]));
        Assert.Equal("old", snapshot["settings_parameters"]!["prompt"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void UnexpectedImageCountReportsCountAndAvoidsBlindRetry(int count)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { images = Enumerable.Repeat("", count).ToArray() }));
        var error = Assert.Throws<ProviderProtocolException>(() => Automatic1111Transport.ParseImage(document.RootElement, new("subject", "avoid")));
        Assert.Contains($"returned {count}", error.Message);
        Assert.Contains("do not automatically retry", error.Message);
    }

    [Theory]
    [InlineData("schema_version", "\"1\"")]
    [InlineData("schema_version", "4")]
    [InlineData("completed_at", "\"yesterday\"")]
    [InlineData("settings_parameters", "[]")]
    [InlineData("settings_limitations", "null")]
    [InlineData("settings_replayable", "\"true\"")]
    [InlineData("lora_tags", "null")]
    public void MalformedSnapshotIsProtocolFailure(string field, string json)
    {
        var snapshot = SnapshotNode();
        snapshot[field] = JsonNode.Parse(json);
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        Assert.Throws<ProviderProtocolException>(() => Replay(document.RootElement, new("subject", "avoid")));
    }

    [Theory]
    [InlineData("settings_replayable", "false")]
    [InlineData("settings_limitations", "[\"missing setting\"]")]
    public void NonReplayableSnapshotFailsWithoutFallback(string field, string json)
    {
        var snapshot = SnapshotNode();
        snapshot[field] = JsonNode.Parse(json);
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        Assert.Throws<ProviderUnavailableException>(() => Replay(document.RootElement, new("subject", "avoid")));
    }

    [Theory]
    [InlineData("Unknown", "[]")]
    [InlineData("Extra options", "[true]")]
    [InlineData("demofusion", "[true]")]
    [InlineData("ControlNet", "[{\"enabled\":\"true\"}]")]
    [InlineData("Seed", "[-1]")]
    [InlineData("Tiled Diffusion", "[true,\"MultiDiffusion\",true,true,1024,1024,96,96,48,4,\"None\",2,false,10,1,1,64,false,true,false,false]")]
    public void UnsupportedExtensionContractsFailExplicitly(string name, string args)
    {
        var snapshot = SnapshotNode();
        snapshot["settings_parameters"]!["alwayson_scripts"]![name] = new JsonObject { ["args"] = JsonNode.Parse(args) };
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        Assert.Throws<ProviderUnavailableException>(() => Replay(document.RootElement, new("subject", "avoid")));
    }

    [Fact]
    public void DuplicateSnapshotFieldsFailExplicitly()
    {
        using var document = JsonDocument.Parse("""{"schema_version":3,"lora_tags":[],"settings_replayable":true,"settings_limitations":[],"schema_version":1}""");
        Assert.Throws<ProviderProtocolException>(() => Replay(document.RootElement, new("subject", "avoid")));
    }

    [Theory]
    [InlineData("Automatic", false)]
    [InlineData("auto", false)]
    [InlineData("None", true)]
    [InlineData("vae.safetensors", true)]
    public void ExplicitVaeSelectionWinsOverPerCheckpointPreferences(string vae, bool expected)
    {
        var snapshot = SnapshotNode();
        snapshot["settings_parameters"]!["override_settings"]!["sd_vae"] = vae;
        snapshot["settings_parameters"]!["override_settings"]!["sd_vae_overrides_per_model_preferences"] = false;
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var replay = Replay(document.RootElement, new("subject", "avoid"));
        Assert.Equal(expected, replay["override_settings"]!["sd_vae_overrides_per_model_preferences"]!.GetValue<bool>());
    }

    [Fact]
    public async Task MissingSnapshotNeverFetchesCatalogOrGenerates()
    {
        var calls = 0;
        var adapter = Adapter((request, _) =>
        {
            calls++;
            Assert.EndsWith("/generation/last", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }, serveCatalog: false);
        var exception = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.GenerateAsync(Provider(), new("subject", "avoid"), CancellationToken.None));
        Assert.Contains("successful", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SnapshotResponseIsBoundedBeforeGeneration()
    {
        var calls = 0;
        var adapter = Adapter((_, _) =>
        {
            calls++;
            var response = Json(SnapshotNode().ToJsonString());
            response.Content.Headers.ContentLength = Automatic1111Transport.MaxSnapshotBytes + 1;
            return Task.FromResult(response);
        }, serveCatalog: false);
        await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.GenerateAsync(Provider(), new("subject", "avoid"), CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task MissingVaeNeverGeneratesWithSilentFallback()
    {
        var paths = new List<string>();
        var adapter = Adapter((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return Task.FromResult(path.EndsWith("/generation/last", StringComparison.Ordinal)
                ? Json(SnapshotNode().ToJsonString()) : path.EndsWith("/sd-models", StringComparison.Ordinal)
                    ? Json("""[{"title":"checkpoint.safetensors"}]""") : Json("[]"));
        }, serveCatalog: false);
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.GenerateAsync(Provider(), new("subject", "avoid"), CancellationToken.None));
        Assert.Contains("VAE", error.Message, StringComparison.Ordinal);
        Assert.Equal(3, paths.Count);
        Assert.EndsWith("/sd-vae", paths[^1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("txt2img", "txt2img")]
    [InlineData("txt2img", "img2img")]
    [InlineData("img2img", "txt2img")]
    [InlineData("img2img", "img2img")]
    public async Task RequestedModeOverridesSnapshotModeAndUsesOnlyExplicitSource(string mode, string snapshotMode)
    {
        var snapshot = SnapshotNode();
        snapshot["schema_version"] = 3;
        snapshot["generation_type"] = snapshotMode;
        snapshot["settings_parameters"]!["init_images"] = new JsonArray("discarded stale source");
        var posts = 0;
        var adapter = Adapter(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
                return path.EndsWith("/generation/last", StringComparison.Ordinal)
                    ? Json(snapshot.ToJsonString())
                    : path.EndsWith("/sd-vae", StringComparison.Ordinal)
                        ? Json("""[{"model_name":"vae.safetensors"}]""")
                        : Json("""[{"title":"checkpoint.safetensors"}]""");
            posts++;
            Assert.Equal($"/root/sdapi/v1/{mode}", path);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = body.RootElement;
            Assert.Equal("new subject", root.GetProperty("prompt").GetString());
            Assert.Equal("unwanted features", root.GetProperty("negative_prompt").GetString());
            Assert.Equal(1024, root.GetProperty("width").GetInt32());
            Assert.Equal(1024, root.GetProperty("height").GetInt32());
            Assert.InRange(root.GetProperty("seed").GetInt64(), 0, uint.MaxValue);
            Assert.InRange(root.GetProperty("subseed").GetInt64(), 0, uint.MaxValue);
            Assert.Equal(0, root.GetProperty("subseed_strength").GetInt32());
            Assert.Equal(1, root.GetProperty("batch_size").GetInt32());
            Assert.Equal(1, root.GetProperty("n_iter").GetInt32());
            if (mode == "img2img")
            {
                Assert.Equal(0.5, root.GetProperty("denoising_strength").GetDouble());
                Assert.Equal(Convert.ToBase64String(Png), root.GetProperty("init_images")[0].GetString());
                Assert.False(root.GetProperty("enable_hr").GetBoolean());
            }
            else
            {
                Assert.False(root.TryGetProperty("init_images", out var ignoredSource));
                Assert.Equal(0.4, root.GetProperty("denoising_strength").GetDouble());
            }
            return ImageResponse();
        }, serveCatalog: false);

        var result = await adapter.GenerateAsync(Provider(), mode == "img2img"
            ? Edit("new subject", "unwanted features") : new("new subject", "unwanted features"), CancellationToken.None);
        Assert.Equal(1, posts);
        Assert.Equal(Png, result.Content);
    }

    [Fact]
    public void Img2ImgReplayRemovesInpaintingWithoutMutatingSnapshotOrOtherSettings()
    {
        var snapshot = Img2ImgSnapshot();
        var parameters = snapshot["settings_parameters"]!;
        parameters["mask"] = "deliberately discarded mask";
        foreach (var key in new[] { "mask_blur", "mask_blur_x", "mask_blur_y", "inpainting_fill", "inpaint_full_res", "inpaint_full_res_padding", "inpainting_mask_invert" })
            parameters[key] = 1;
        parameters["resize_mode"] = 2;
        parameters["alwayson_scripts"]!["Soft Inpainting"] = JsonNode.Parse("""{"args":[true,1,0.5,4,0,0.5,2]}""");
        parameters["alwayson_scripts"]!["ControlNet"]!["args"] = new JsonArray(
            new JsonObject { ["enabled"] = true, ["module"] = "inpaint_only", ["model"] = "control-inpaint", ["mask"] = "unused" },
            new JsonObject { ["enabled"] = true, ["module"] = "canny", ["model"] = "control-canny", ["image"] = Convert.ToBase64String(Png), ["mask"] = "unused", ["weight"] = 0.75 });
        var original = snapshot.ToJsonString();
        using var document = JsonDocument.Parse(original);

        var replay = Replay(document.RootElement,
            Edit("subject", "avoid"));

        foreach (var key in new[] { "mask", "mask_blur", "mask_blur_x", "mask_blur_y", "inpainting_fill", "inpaint_full_res", "inpaint_full_res_padding", "inpainting_mask_invert" })
            Assert.False(replay.ContainsKey(key), key);
        Assert.Equal(0, replay["resize_mode"]!.GetValue<int>());
        Assert.Equal(0.5, replay["denoising_strength"]!.GetValue<double>());
        Assert.False(replay["alwayson_scripts"]!["Soft Inpainting"]!["args"]![0]!.GetValue<bool>());
        var units = replay["alwayson_scripts"]!["ControlNet"]!["args"]!;
        Assert.False(units[0]!["enabled"]!.GetValue<bool>());
        Assert.True(units[1]!["enabled"]!.GetValue<bool>());
        Assert.Equal(0.75, units[1]!["weight"]!.GetValue<double>());
        Assert.Equal(Convert.ToBase64String(Png), units[1]!["image"]!.GetValue<string>());
        Assert.False(units[0]!.AsObject().ContainsKey("mask"));
        Assert.False(units[1]!.AsObject().ContainsKey("mask"));
        Assert.Equal(original, snapshot.ToJsonString());
        Assert.Equal(original, document.RootElement.GetRawText());
    }

    [Fact]
    public void OldMultipleSourceImagesCannotLeakIntoTxt2Img()
    {
        var snapshot = Img2ImgSnapshot();
        snapshot["settings_parameters"]!["init_images"]!.AsArray().Add(Convert.ToBase64String(Png));
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var replay = Replay(document.RootElement, new("subject", "avoid"));
        Assert.False(replay.ContainsKey("init_images"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"/tmp/control.png\"")]
    [InlineData("\"YWJj\"")]
    public void EnabledNonInpaintControlNetCannotReuseStoredImage(string image)
    {
        var snapshot = Img2ImgSnapshot();
        snapshot["settings_parameters"]!["alwayson_scripts"]!["ControlNet"]!["args"] = new JsonArray(
            new JsonObject { ["enabled"] = true, ["module"] = "canny", ["model"] = "control-canny", ["image"] = JsonNode.Parse(image) });
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var textReplay = Replay(document.RootElement, new("subject", "avoid"));
        Assert.False(textReplay["alwayson_scripts"]!["ControlNet"]!["args"]![0]!["enabled"]!.GetValue<bool>());
        Assert.Null(textReplay["alwayson_scripts"]!["ControlNet"]!["args"]![0]!["image"]);
        var replay = Replay(document.RootElement,
            Edit("subject", "avoid"));
        Assert.Equal(Convert.ToBase64String(Png), replay["alwayson_scripts"]!["ControlNet"]!["args"]![0]!["image"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void LegacySchemaRequiresFreshSettingsSnapshot(int version)
    {
        var snapshot = Img2ImgSnapshot();
        snapshot["schema_version"] = version;
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        Assert.Throws<ProviderUnavailableException>(() => Replay(document.RootElement, new("subject", "avoid")));
    }

    [Fact]
    public void AggregateInputImageLimitIncludesInitImageAndControlNetImages()
    {
        var snapshot = Img2ImgSnapshot();
        var largest = new SourceImage(new byte[SourceImage.MaxBytes], 1024, 1024);
        var units = new JsonArray();
        for (var i = 0; i < 4; i++)
            units.Add(new JsonObject { ["enabled"] = true, ["module"] = "canny", ["model"] = "control-canny" });
        snapshot["settings_parameters"]!["alwayson_scripts"]!["ControlNet"]!["args"] = units;
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var error = Assert.Throws<ProviderUnavailableException>(() => Replay(document.RootElement,
            new("subject", "avoid", Edit: new(largest, 0.5))));
        Assert.Contains("too large for the saved ControlNet units", error.Message, StringComparison.Ordinal);
        // The largest source fits without them.
        units.Clear();
        using var plain = JsonDocument.Parse(snapshot.ToJsonString());
        Assert.NotNull(Replay(plain.RootElement, new("subject", "avoid", Edit: new(largest, 0.5))));
    }

    [Fact]
    public void ReplayFailureReportsBoundedActionableLimitationsWithoutPromptOrAssets()
    {
        var snapshot = SnapshotNode();
        snapshot["settings_replayable"] = false;
        snapshot["settings_limitations"] = new JsonArray("ControlNet input image missing", "token_merging_ratio_img2img incorrectly filtered",
            new string('x', 5000), "fourth limitation", "fifth limitation");
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var error = Assert.Throws<ProviderUnavailableException>(() =>
            Replay(document.RootElement, new("private prompt", "private exclusions")));
        Assert.Contains("ControlNet input image missing", error.Message);
        Assert.Contains("token_merging_ratio_img2img", error.Message);
        Assert.Contains("Do not retry", error.Message);
        Assert.Contains("additional limitations omitted", error.Message);
        Assert.DoesNotContain("private prompt", error.Message);
        Assert.DoesNotContain("fifth limitation", error.Message);
        Assert.InRange(error.Message.Length, 1, 1000);
    }

    private static JsonObject Img2ImgSnapshot()
    {
        var snapshot = SnapshotNode();
        snapshot["schema_version"] = 3;
        snapshot["generation_type"] = "img2img";
        snapshot["settings_parameters"]!["init_images"] = new JsonArray(Convert.ToBase64String(Png));
        return snapshot;
    }

    [Fact]
    public void IncompleteOldAssetsDoNotBlockIndependentReusableSettings()
    {
        var snapshot = Img2ImgSnapshot();
        snapshot["replayable"] = false;
        snapshot["limitations"] = new JsonArray("init image was not retained", "ControlNet old image missing");
        snapshot["parameters"] = new JsonObject { ["prompt"] = "never reuse this", ["init_images"] = new JsonArray("old input") };
        snapshot["generation_type"] = "inpainting";
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var replay = Replay(document.RootElement, new("new subject", "new exclusions"));
        Assert.Equal("new subject", replay["prompt"]!.GetValue<string>());
        Assert.Equal("new exclusions", replay["negative_prompt"]!.GetValue<string>());
        Assert.False(replay.ContainsKey("init_images"));
        Assert.Equal(12, replay["steps"]!.GetValue<int>());
    }

    [Fact]
    public void PlainTxt2ImgDoesNotUseOldDenoise()
    {
        var snapshot = SnapshotNode();
        snapshot["settings_parameters"]!["enable_hr"] = false;
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var replay = Replay(document.RootElement, new("subject", "avoid"));
        Assert.False(replay.ContainsKey("denoising_strength"));
    }

    [Fact]
    public void AMaskedEditPaintsOnlyThePartAndGuidesByNothingElse()
    {
        var snapshot = Img2ImgSnapshot();
        var parameters = snapshot["settings_parameters"]!;
        parameters["mask"] = "old mask";
        parameters["inpaint_full_res"] = false;
        parameters["mask_blur_x"] = 40;
        parameters["override_settings"]!["return_mask"] = true;
        parameters["alwayson_scripts"]!["ControlNet"]!["args"] = new JsonArray(
            new JsonObject { ["enabled"] = true, ["module"] = "depth", ["model"] = "control-depth" });
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        byte[] mask = [1, 2, 3];
        var replay = Replay(document.RootElement, new("a vase", "blur", Edit: new(new(Png, 2000, 1000), 1, mask, InvertMask: true)));
        Assert.Equal(Convert.ToBase64String(Png), replay["init_images"]![0]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(mask), replay["mask"]!.GetValue<string>());
        Assert.Equal(1, replay["inpainting_mask_invert"]!.GetValue<int>());
        Assert.Equal(1, replay["denoising_strength"]!.GetValue<double>());
        Assert.True(replay["inpaint_full_res"]!.GetValue<bool>());
        Assert.Equal(64, replay["inpaint_full_res_padding"]!.GetValue<int>());
        Assert.Equal(8, replay["mask_blur"]!.GetValue<int>());
        Assert.Equal(1, replay["inpainting_fill"]!.GetValue<int>());
        Assert.False(replay.ContainsKey("mask_blur_x"));
        foreach (var key in new[] { "return_mask", "return_mask_composite", "return_grid" })
            Assert.False(replay["override_settings"]![key]!.GetValue<bool>(), key);
        // A structure guide of the old picture would keep the shape of what is replaced.
        var unit = replay["alwayson_scripts"]!["ControlNet"]!["args"]![0]!;
        Assert.False(unit["enabled"]!.GetValue<bool>());
        Assert.Null(unit["image"]);
    }

    [Fact]
    public void AMaskedResultHasTheSourceSizeAndAnEmptyMaskIsRefused()
    {
        var request = new ProviderImageGenerationRequest("a vase", "blur", Edit: new(new(Png, 2000, 1000), 1, [1]));
        static JsonDocument Answer(string extra) => JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            images = new[] { Convert.ToBase64String(Png) },
            info = """{"seed":5,"width":1024,"height":1024,"extra_generation_params":{""" + extra + "}}"
        }));
        using var painted = Answer("\"Inpaint area\":\"Only masked\"");
        var image = Automatic1111Transport.ParseImage(painted.RootElement, request);
        Assert.Equal((2000, 1000, 5L), (image.Width, image.Height, image.Seed));
        // A1111 repaints the whole picture when the mask marks nothing, which is no answer to the request.
        using var blank = Answer("");
        Assert.Contains("leaves nothing to repaint", Assert.Throws<ProviderProtocolException>(() =>
            Automatic1111Transport.ParseImage(blank.RootElement, request)).Message, StringComparison.Ordinal);
    }

    // The server's last generation is Harness's own run after every call. Its settings are not the user's: an edit has no
    // high-resolution pass, and text no ControlNet. The next call goes back to what the user tuned.
    [Fact]
    public async Task OwnRunsNeverBecomeTheSettingsOfTheNextOne()
    {
        var last = SnapshotNode();
        var sent = new List<JsonNode>();
        var fail = false;
        var adapter = Adapter(async (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return request.RequestUri!.AbsolutePath.EndsWith("/generation/last", StringComparison.Ordinal) ? Json(last.ToJsonString())
                    : request.RequestUri.AbsolutePath.EndsWith("/sd-vae", StringComparison.Ordinal) ? Json("""[{"model_name":"vae.safetensors"}]""")
                    : Json("""[{"title":"checkpoint.safetensors"}]""");
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!;
            sent.Add(body);
            last["settings_parameters"] = body.DeepClone();
            return fail ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : ImageResponse();
        }, serveCatalog: false);
        var provider = Provider();
        Task Run(ProviderImageGenerationRequest request) => adapter.GenerateAsync(provider, request, CancellationToken.None);

        await Run(Edit("edit", "blur"));
        await Run(new("text", "blur"));
        Assert.False(sent[0]["enable_hr"]!.GetValue<bool>());
        Assert.True(sent[1]["enable_hr"]!.GetValue<bool>());
        Assert.Equal(9, sent[1]["hr_second_pass_steps"]!.GetValue<int>());
        Assert.Equal(0.4, sent[1]["denoising_strength"]!.GetValue<double>());

        // Also when the answer to the edit was lost.
        fail = true;
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => Run(Edit("edit", "blur")));
        fail = false;
        await Run(new("text", "blur"));
        Assert.True(sent[3]["enable_hr"]!.GetValue<bool>());

        // A run of the user's own changes them, also one that reuses the seed of Harness's last picture.
        last = SnapshotNode();
        last["settings_parameters"]!["seed"] = sent[3]["seed"]!.DeepClone();
        last["settings_parameters"]!["subseed"] = 987654;
        last["settings_parameters"]!["steps"] = 33;
        await Run(Edit("edit", "blur"));
        await Run(new("text", "blur"));
        Assert.All(sent[4..], body => Assert.Equal(33, body["steps"]!.GetValue<int>()));
        Assert.Equal(sent.Count, sent.Select(body => body["seed"]!.GetValue<long>()).Distinct().Count());
        // Another provider's server may use the same seed.
        Assert.False(sent[4]["enable_hr"]!.GetValue<bool>());
        await adapter.GenerateAsync(Provider(), new("text", "blur"), CancellationToken.None);
        Assert.True(sent[6]["enable_hr"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UpscalingUsesOneCallAndNeverReadsTheLastGeneration()
    {
        var paths = new List<string>();
        var adapter = Adapter(async (request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath["/root/sdapi/v1/".Length..]);
            if (request.Method == HttpMethod.Get) return Json("""[{"name":"None"},{"name":"ESRGAN_4x"},{"name":"R-ESRGAN 4x+"},{"name":"R-ESRGAN 4x+ Anime6B"}]""");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(Convert.ToBase64String(Png), body.RootElement.GetProperty("image").GetString());
            Assert.Equal(3, body.RootElement.GetProperty("upscaling_resize").GetInt32());
            Assert.Equal("R-ESRGAN 4x+", body.RootElement.GetProperty("upscaler_1").GetString());
            return Json(JsonSerializer.Serialize(new { html_info = "", image = Convert.ToBase64String(Png) }));
        }, serveCatalog: false);
        // The server rounds 2403 × 1815 down to steps of 8.
        var image = await adapter.UpscaleAsync(Provider(), new(new(Png, 801, 605), 3, Drawing: false), CancellationToken.None);
        Assert.Equal((2400, 1808, null), (image.Width, image.Height, image.Seed));
        Assert.Equal(["upscalers", "extra-single-image"], paths);
    }

    [Theory]
    [InlineData(false, """[{"name":"ESRGAN_4x"},{"name":"R-ESRGAN 4x+"}]""", "R-ESRGAN 4x+")]
    [InlineData(false, """[{"name":"RealESRGAN_x4plus_anime_6B"},{"name":"ESRGAN_4x"}]""", "ESRGAN_4x")]
    [InlineData(true, """[{"name":"R-ESRGAN 4x+"},{"name":"RealESRGAN_x4plus_anime_6B"}]""", "RealESRGAN_x4plus_anime_6B")]
    [InlineData(true, """[{"name":"R-ESRGAN 4x+"},{"name":"SwinIR 4x"}]""", "R-ESRGAN 4x+")]
    [InlineData(false, """[{"name":"Lanczos"},{"name":null},7]""", null)]
    public void TheUpscalerFollowsTheKindOfPicture(bool drawing, string catalog, string? expected)
    {
        using var document = JsonDocument.Parse(catalog);
        if (expected is not null) Assert.Equal(expected, Automatic1111Transport.ChooseUpscaler(document.RootElement, drawing));
        else Assert.Contains("ImageMagick", Assert.Throws<ProviderUnavailableException>(() =>
            Automatic1111Transport.ChooseUpscaler(document.RootElement, drawing)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SavedLoraSelectionsAugmentOnlyNewPositivePromptAndEchoValidation()
    {
        var snapshot = SnapshotNode();
        snapshot["lora_tags"] = new JsonArray("<lora:style:0.75>", "<lora:detail:-.5>");
        var posts = 0;
        var adapter = Adapter(async (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return request.RequestUri!.AbsolutePath.EndsWith("/generation/last", StringComparison.Ordinal)
                    ? Json(snapshot.ToJsonString())
                    : request.RequestUri.AbsolutePath.EndsWith("/sd-vae", StringComparison.Ordinal)
                        ? Json("""[{"model_name":"vae.safetensors"}]""")
                        : Json("""[{"title":"checkpoint.safetensors"}]""");
            posts++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            const string expected = "<lora:style:0.75> <lora:detail:-.5> new subject";
            Assert.Equal(expected, body.RootElement.GetProperty("prompt").GetString());
            Assert.Equal("exclude", body.RootElement.GetProperty("negative_prompt").GetString());
            return Json(JsonSerializer.Serialize(new
            {
                images = new[] { Convert.ToBase64String(Png) },
                parameters = new { prompt = expected, negative_prompt = "exclude" }
            }));
        }, serveCatalog: false);
        var result = await adapter.GenerateAsync(Provider(), new("new subject", "exclude"), CancellationToken.None);
        Assert.Equal(Png, result.Content);
        Assert.Equal(1, posts);
    }

    [Theory]
    [InlineData("<lora:model:NaN>")]
    [InlineData("<lora:model:Infinity>")]
    [InlineData("old descriptive prompt")]
    [InlineData("<lora:model:1> old prompt")]
    [InlineData("<lora:model:1:2:3:4>")]
    [InlineData("<lora:model:te=NaN>")]
    [InlineData("<lora:model:dyn=1.5>")]
    [InlineData("<lora:model:unknown=1>")]
    public void InvalidLoraSelectionCannotLeakOldPromptText(string tag)
    {
        var snapshot = SnapshotNode();
        snapshot["lora_tags"] = new JsonArray(tag);
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        Assert.Throws<ProviderProtocolException>(() => Replay(document.RootElement, new("subject", "exclude")));
    }

    [Theory]
    [InlineData("<lora:model>")]
    [InlineData("<lora:model:1:2>")]
    [InlineData("<lora:model:0.5:0.75:16>")]
    [InlineData("<lora:model:te=.5:unet=1e-1:dyn=8>")]
    [InlineData("<lora:model:0.7:unet=0.4>")]
    [InlineData("<lora:style adapter:te=0:unet=-.5>")]
    public void NativeLoraParametersArePreservedWithoutReplacingAgentPrompts(string tag)
    {
        var snapshot = SnapshotNode();
        snapshot["lora_tags"] = new JsonArray(tag);
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var payload = Replay(document.RootElement, new("new subject", "new exclusions"));
        Assert.Equal(tag + " new subject", payload["prompt"]!.GetValue<string>());
        Assert.Equal("new exclusions", payload["negative_prompt"]!.GetValue<string>());
    }

    [Fact]
    public void FlatControlNetOverridesCannotReenableInpainting()
    {
        var snapshot = Img2ImgSnapshot();
        var parameters = snapshot["settings_parameters"]!.AsObject();
        parameters["control_net_enabled"] = true;
        parameters["control_net_module"] = "inpaint_only";
        parameters["control_net_model"] = "control-inpaint";
        parameters["control_net_enabled2"] = true;
        parameters["control_net_module2"] = "canny";
        parameters["control_net_model2"] = "control-canny";
        parameters["control_net_image2"] = Convert.ToBase64String(Png);
        parameters["control_net_weight2"] = 0.42;
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        var textReplay = Replay(document.RootElement, new("subject", "avoid"));
        Assert.DoesNotContain(textReplay, entry => entry.Key.StartsWith("control_net_", StringComparison.Ordinal));
        foreach (var unit in textReplay["alwayson_scripts"]!["ControlNet"]!["args"]!.AsArray())
        {
            Assert.False(unit!["enabled"]!.GetValue<bool>());
            Assert.Null(unit["image"]);
        }
        var replay = Replay(document.RootElement,
            Edit("subject", "avoid"));
        Assert.DoesNotContain(replay, entry => entry.Key.StartsWith("control_net_", StringComparison.Ordinal));
        var units = replay["alwayson_scripts"]!["ControlNet"]!["args"]!.AsArray();
        Assert.False(units[0]!["enabled"]!.GetValue<bool>());
        Assert.True(units[1]!["enabled"]!.GetValue<bool>());
        Assert.Equal("canny", units[1]!["module"]!.GetValue<string>());
        Assert.Equal(0.42, units[1]!["weight"]!.GetValue<double>());
        Assert.Equal(Convert.ToBase64String(Png), units[1]!["image"]!.GetValue<string>());
        Assert.True(parameters["control_net_enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void LegacyControlNetAliasesWithoutUnitsCannotCreateImplicitInpainting()
    {
        var snapshot = Img2ImgSnapshot();
        snapshot["settings_parameters"]!["alwayson_scripts"]!["ControlNet"]!["args"] = new JsonArray();
        snapshot["settings_parameters"]!["control_net_enabled"] = true;
        snapshot["settings_parameters"]!["control_net_module"] = "inpaint_only";
        using var document = JsonDocument.Parse(snapshot.ToJsonString());
        Assert.Throws<ProviderUnavailableException>(() =>
            Replay(document.RootElement, new("subject", "avoid")));
    }

    [Fact]
    public async Task ConfigurationFailuresSayWhatAnAdministratorCanCheck()
    {
        async Task<string> Fails(Func<HttpRequestMessage, Task<HttpResponseMessage>> response, bool serveCatalog) =>
            (await Assert.ThrowsAsync<ProviderUnavailableException>(() => Adapter((request, _) => response(request), serveCatalog)
                .GenerateAsync(Provider(), new("A lighthouse", "fog"), CancellationToken.None))).Message;

        // A stock server (no customized endpoint) and a wrong base URL answer the snapshot route with 404, as a server with no generation yet does.
        var missing = await Fails(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)), serveCatalog: false);
        Assert.Contains("Complete a successful txt2img generation in A1111 first", missing, StringComparison.Ordinal);
        Assert.Contains("lacks the customized /sdapi/v1/generation/last endpoint or the provider's base URL is wrong", missing, StringComparison.Ordinal);
        Assert.Contains("No image was generated", missing, StringComparison.Ordinal);
        Assert.Equal("Image provider returned HTTP 401. The request was not retried. An Administrator can check the provider's credential in Settings → Providers.",
            await Fails(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)), serveCatalog: false));
        Assert.Equal("Image provider returned HTTP 500. The request was not retried.",
            await Fails(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)), serveCatalog: true));
        Assert.Equal("Image provider could not be reached (the connection failed); no image was generated. "
            + "An Administrator can check that the server is running and the provider's base URL in Settings → Providers.",
            await Fails(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"), serveCatalog: false));
        Assert.Contains("stock AUTOMATIC1111 is not enough",
            Automatic1111ProviderAdapter.PluginDescriptor.ConfigurationFields.Single(field => field.Key == "baseUrl").HelpText, StringComparison.Ordinal);
    }

    private const long Seed = 4242;
    private const long Subseed = 2424;

    private static JsonObject Replay(JsonElement snapshot, ProviderImageGenerationRequest request) =>
        Automatic1111Transport.PrepareReplay(snapshot, request, new(Seed, Subseed));

    private static ProviderImageGenerationRequest Edit(string prompt, string negativePrompt) =>
        new(prompt, negativePrompt, Edit: new(new SourceImage(Png, 1024, 1024), 0.5));

    private static ProviderConfig Provider(string configuration = "{}") => new(
        Guid.NewGuid(), Guid.NewGuid(), "Images", ProviderTypes.Automatic1111,
        new Uri("https://images.invalid/root/"), "checkpoint.safetensors", TimeSpan.FromSeconds(10),
        true, 0, ConfigurationJson: configuration);

    private static Automatic1111ProviderAdapter Adapter(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler, bool serveCatalog = true) =>
        new(new(new StubFactory(new StubHandler((request, token) =>
            serveCatalog && request.Method == HttpMethod.Get
                && request.RequestUri!.AbsolutePath.EndsWith("/sdapi/v1/generation/last", StringComparison.Ordinal)
                ? Task.FromResult(Json(SnapshotNode().ToJsonString()))
                : serveCatalog && request.Method == HttpMethod.Get
                    && request.RequestUri!.AbsolutePath.EndsWith("/sdapi/v1/sd-vae", StringComparison.Ordinal)
                    ? Task.FromResult(Json("""[{"model_name":"vae.safetensors"}]"""))
                : serveCatalog && request.Method == HttpMethod.Get
                && request.RequestUri!.AbsolutePath.EndsWith("/sdapi/v1/sd-models", StringComparison.Ordinal)
                ? Task.FromResult(Json("""[{"title":"checkpoint.safetensors","hash":null}]"""))
                : handler(request, token)))));

    private static JsonObject SnapshotNode() => JsonNode.Parse("""
        {"schema_version":3,"lora_tags":[],"settings_replayable":true,"settings_limitations":[],"completed_at":"2026-09-06T20:11:09.119038Z","generation_type":"txt2img","replayable":true,"limitations":[],
         "settings_parameters":{"prompt":"old","negative_prompt":"old negative","styles":["old style"],"steps":12,"cfg_scale":5,"sampler_name":"Euler","scheduler":"Automatic",
          "seed":123,"subseed":456,"width":512,"height":768,"enable_hr":true,"hr_scale":2,"hr_second_pass_steps":9,"denoising_strength":0.4,
          "override_settings":{"sd_model_checkpoint":"checkpoint.safetensors","sd_vae":"vae.safetensors","CLIP_stop_at_last_layers":2,"enable_pnginfo":true},
          "alwayson_scripts":{"Seed":{"args":[123,false,456,0,0,0]},"Sampler":{"args":[20,"DPM++ 2M","Automatic"]},"Refiner":{"args":[false,"",0.8]},
           "Extra options":{"args":[]},"Hypertile":{"args":[]},"Tiled VAE":{"args":[false,3072,256,true,true,true,false]},
           "OpenClaw Denoise Ramp":{"args":[0]},"OpenClaw Multi-Sampler":{"args":[false,"",1,0,"Approx cheap"]},
           "ControlNet":{"args":[{"enabled":false,"module":"none","model":"None","weight":1,"resize_mode":"Crop and Resize"},{"enabled":false},{"enabled":false}]},
           "demofusion":{"args":[false,"DemoFusion",false,128,64,4,2,false,10,1,1,64,false,true,3,1,1,true,0.85,0.6,4,false]},
           "Dynamic Thresholding (CFG Scale Fix)":{"args":[false,7,100,"Constant",null,"Constant",null,4,true,"MEAN","AD",1]},
           "Incantations":{"args":[false,11,0,150,false,0,0,150,false,"Constant",0,100,false]},
           "TeaCache":{"args":[false,0.25,4,0.35,0.9]},"Comments":{"args":[]}}}}
        """)!.AsObject();

    private static HttpResponseMessage ImageResponse(byte[]? image = null, string? info = null)
    {
        var payload = new Dictionary<string, object> { ["images"] = new[] { Convert.ToBase64String(image ?? Png) } };
        if (info is not null) payload["info"] = info;
        return Json(JsonSerializer.Serialize(payload));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(Automatic1111Transport.HttpClientName, name);
            return new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
