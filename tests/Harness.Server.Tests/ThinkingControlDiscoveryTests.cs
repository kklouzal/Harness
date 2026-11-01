using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ThinkingControlDiscoveryTests
{
    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.TensorFold)]
    public async Task NullSelectionHonorsDefaultWithoutMetadataOrControl(string type)
    {
        var discovery = new ThinkingControlDiscovery(new Factory(_ => throw new Exception("No discovery expected")));
        var control = await discovery.ResolveSelectionAsync(Provider(type), null, CancellationToken.None);
        var payload = new Dictionary<string, object?>();
        control.Apply(payload, true);
        Assert.Empty(payload);
        Assert.Same(ThinkingControl.Unknown, control);
    }

    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.TensorFold)]
    public async Task SupportedBinarySelectionsSendResolvedBooleanAndCacheOneProfile(string type)
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            requests++;
            Assert.DoesNotContain("completions", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.Qwen3Template });
            Assert.NotNull(request.Content!.Headers.ContentLength);
            Assert.False(request.Headers.TransferEncodingChunked == true);
            using var body = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                && kwargs.GetProperty("enable_thinking").GetBoolean();
            return type == ProviderTypes.TensorFold ? Envelope(enabled ? 1 : 0)
                : type == ProviderTypes.Vllm ? JsonSerializer.Serialize(new { tokens = new[] { enabled ? 1 : 0 } })
                : JsonSerializer.Serialize(new { prompt = enabled ? "<think>" : "</think>" });
        }));
        var provider = Provider(type);
        Assert.Equal(["off", "on"], await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        var count = requests;
        foreach (var (selection, expected) in new[] { ("off", false), ("on", true), ("none", false) })
        {
            var payload = new Dictionary<string, object?>();
            (await discovery.ResolveSelectionAsync(provider, selection, CancellationToken.None)).Apply(payload, true);
            Assert.False(payload.ContainsKey("reasoning_effort"));
            var kwargs = Assert.IsType<Dictionary<string, object?>>(payload["chat_template_kwargs"]);
            Assert.Equal(expected, ((JsonElement)kwargs["enable_thinking"]!).GetBoolean());
        }
        Assert.Equal(count, requests);
        Assert.Equal(5, count);
    }

    [Fact]
    public async Task DistinctArbitraryInterpolationDoesNotEstablishModelSupport()
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            return "{\"chat_template\":\"{{ reasoning_effort }} {{ enable_thinking }}\"}";
        }));
        var provider = Provider(ProviderTypes.Vllm) with { Model = "Qwen3.8-Flash-Next" };
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => discovery.ResolveSelectionAsync(provider, "high", CancellationToken.None));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task GptOssDoesNotRequireDisabledBaselineAndTokenizeUsesNormalizedKwargs()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get)
                return JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.GptOssTemplate });
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.False(body.RootElement.TryGetProperty("reasoning_effort", out _));
            var kwargs = body.RootElement.GetProperty("chat_template_kwargs");
            Assert.True(kwargs.GetProperty("enable_thinking").GetBoolean());
            var effort = kwargs.GetProperty("reasoning_effort").GetString();
            Assert.Contains(effort, new[] { "low", "medium", "high" });
            return JsonSerializer.Serialize(new { tokens = new[] { effort == "low" ? 1 : effort == "medium" ? 2 : 3 } });
        }));
        var provider = Provider(ProviderTypes.Vllm);
        Assert.Equal(["low", "medium", "high"], await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        var profile = await discovery.ResolveProfileAsync(provider, CancellationToken.None);
        Assert.Equal("reasoning", profile.ReasoningReplayField);
        Assert.False(profile.SupportsExactChatCounting);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => discovery.ResolveSelectionAsync(provider, "none", CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => discovery.ResolveSelectionAsync(provider, "max", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownConfiguredContradictionUsesExpectedProviderProtocolFailure(bool maintenanceControl)
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get)
                return JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.GptOssTemplate });
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var effort = body.RootElement.GetProperty("chat_template_kwargs").GetProperty("reasoning_effort").GetString();
            return JsonSerializer.Serialize(new { tokens = new[] { effort == "low" ? 1 : effort == "medium" ? 2 : 3 } });
        }));
        var provider = Provider(ProviderTypes.Vllm) with
        {
            ConfigurationJson = """{"thinkingKeyword":"enable_thinking","thinkingOnValue":"true","thinkingOffValue":"false"}"""
        };
        if (maintenanceControl)
            await Assert.ThrowsAsync<ProviderProtocolException>(() => discovery.ResolveAsync(provider, CancellationToken.None));
        else
            await Assert.ThrowsAsync<ProviderProtocolException>(() => discovery.ResolveProfileAsync(provider, CancellationToken.None));
    }

    [Fact]
    public async Task TensorFoldCanonicalEffortsRemainCanonicalAndSupportedAliasesResolve()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var effort = body.RootElement.TryGetProperty("reasoning_effort", out var level) ? level.GetString() : null;
            Assert.DoesNotContain(effort, new[] { "minimal", "high", "max", "none" });
            var enabled = !body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                || !kwargs.TryGetProperty("enable_thinking", out var flag) || flag.GetBoolean();
            return Envelope(!enabled ? 0 : effort switch { "low" => 1, "medium" => 2, "xhigh" => 3, _ => 4 },
                efforts: ["low", "medium", "xhigh"], fingerprint: FlashNextHash);
        }));
        var provider = Provider(ProviderTypes.TensorFold);
        Assert.Equal(["off", "low", "medium", "xhigh"], await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        var payload = new Dictionary<string, object?>();
        (await discovery.ResolveSelectionAsync(provider, "high", CancellationToken.None)).Apply(payload, true);
        Assert.Equal("xhigh", ((JsonElement)payload["reasoning_effort"]!).GetString());
    }

    // The launcher's declared facts for a template Harness has no pin for, through the real
    // metadata and render probes against the /v1/tokenize response shape.
    [Fact]
    public async Task TensorFoldLauncherFactsForAnUnpinnedTemplateBecomeUsableSelections()
    {
        const string capabilities = """{"structured_output":true,"vision":true,"video":true,"reasoning_efforts":[],"thinking_control":{"keyword":"enable_thinking","on_value":true,"off_value":false,"top_level":false},"preserve_reasoning":false,"reasoning_replay_field":"reasoning_content"}""";
        var rendered = new List<bool?>();
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            Assert.Equal("/v1/tokenize", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.True(body.RootElement.GetProperty("return_tokens").GetBoolean());
            bool? enabled = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                ? kwargs.GetProperty("enable_thinking").GetBoolean() : null;
            rendered.Add(enabled);
            return $$"""{"count":1,"model":"model","context_length":8192,"harness_tokenizer_version":1,"tokens":[{{(enabled == true ? 1 : 0)}}],"capabilities":{{capabilities}},"chat_template_sha256":"24d32be0f96bbea1b9e1afd89e19bd4a632ab567c90555c7284be65f5e7f7609"}""";
        }));

        var profile = await discovery.ResolveProfileAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None);

        Assert.Equal(new bool?[] { null, false, false, true, true }, rendered);
        Assert.Equal(["off", "on"], profile.SupportedSelections);
        Assert.Equal("enable_thinking", profile.Toggle.Keyword);
        Assert.Same(profile.Toggle, profile.Toggle.ForRequest(false));
        Assert.Equal(ProviderReasoningReplayPolicy.CurrentUserTurn, profile.ReplayPolicy);
        Assert.Equal("reasoning_content", profile.ReasoningReplayField);
        Assert.True(profile.SupportsStructuredOutput);
    }

    [Fact]
    public async Task AuthoritativeCanonicalTiersAreNotDeduplicatedByRendering()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return Envelope(1,
                efforts: ["low", "medium"], control: false);
        }));
        Assert.Equal(["low", "medium"], await discovery.ResolveReasoningEffortsAsync(
            Provider(ProviderTypes.TensorFold), CancellationToken.None));
    }

    [Fact]
    public async Task EqualAuthoritativeRenderingDoesNotRefuteSupportedControls()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(_ =>
            Envelope(1, efforts: ["low", "medium", "xhigh"], fingerprint: FlashNextHash)));
        var provider = Provider(ProviderTypes.TensorFold);
        Assert.Equal(["off", "low", "medium", "xhigh"],
            await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        var profile = await discovery.ResolveProfileAsync(provider, CancellationToken.None);
        Assert.Equal("xhigh", profile.ReasoningEffortAliases!["high"]);
        Assert.Equal("enable_thinking", profile.Toggle.ForRequest(false).Keyword);
        var payload = new Dictionary<string, object?>();
        (await discovery.ResolveSelectionAsync(provider, "off", CancellationToken.None)).Apply(payload, true);
        Assert.False(((JsonElement)Assert.IsType<Dictionary<string, object?>>(payload["chat_template_kwargs"])
            ["enable_thinking"]!).GetBoolean());
    }

    [Fact]
    public async Task UnstableTierDoesNotLeaveAliasesToAnUnavailableSelection()
    {
        var changing = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var effort = body.RootElement.TryGetProperty("reasoning_effort", out var value) ? value.GetString() : null;
            return Envelope(effort == "xhigh" ? ++changing : 1,
                efforts: ["low", "medium", "xhigh"], fingerprint: FlashNextHash);
        }));
        var profile = await discovery.ResolveProfileAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None);
        Assert.Equal(["off", "low", "medium"], profile.SupportedSelections);
        Assert.False(profile.ReasoningEffortAliases!.ContainsKey("high"));
        Assert.False(profile.ReasoningEffortAliases.ContainsKey("max"));
        Assert.Equal("low", profile.ReasoningEffortAliases["minimal"]);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("surrogate")]
    [InlineData("nul")]
    [InlineData("empty")]
    public async Task InvalidRenderingCannotAdvertiseAControl(string malformed)
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get)
                return JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.Qwen3Template });
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean();
            var text = enabled ? "on" : "off";
            return malformed switch
            {
                "duplicate" => "{\"prompt\":\"ignored\",\"prompt\":\"" + text + "\"}",
                "surrogate" => "{\"prompt\":\"" + text + "\\ud800\"}",
                "nul" => "{\"prompt\":\"" + text + "\\u0000\"}",
                "empty" => "{\"prompt\":\"\"}",
                _ => throw new InvalidOperationException("Unknown fixture")
            };
        }));
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(Provider(ProviderTypes.LlamaCpp), CancellationToken.None));
    }

    [Fact]
    public async Task StableOnAndUnstableOffCannotEstablishToggle()
    {
        var count = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            if (request.Method == HttpMethod.Get)
                return JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.Qwen3Template });
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean();
            return JsonSerializer.Serialize(new { tokens = new[] { enabled ? 1 : ++count + 1 } });
        }));
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(Provider(ProviderTypes.Vllm), CancellationToken.None));
    }

    [Theory]
    [InlineData("harness_tokenizer_version", "2")]
    [InlineData("model", "\"other-model\"")]
    [InlineData("context_length", "0")]
    [InlineData("count", "-1")]
    [InlineData("count", "\"1\"")]
    public async Task TensorFoldCapabilityEnvelopeMustBindTheServedModel(string field, string value)
    {
        var envelope = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Envelope(1))!;
        envelope[field] = JsonDocument.Parse(value).RootElement.Clone();
        var discovery = new ThinkingControlDiscovery(new Factory(_ => JsonSerializer.Serialize(envelope)));
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None));
    }

    [Fact]
    public async Task UnsupportedToggleDoesNotGrantNonReasoningOff()
    {
        var requests = 0;
        var envelope = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Envelope(1))!;
        envelope["capabilities"] = JsonSerializer.SerializeToElement(new { thinking_control = new { supported = false } });
        var discovery = new ThinkingControlDiscovery(new Factory(_ => { requests++; return JsonSerializer.Serialize(envelope); }));
        var control = await discovery.ResolveAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None);
        Assert.Null(control.Keyword);
        Assert.Throws<ProviderUnavailableException>(() => control.ForRequest(false));
        Assert.Throws<ProviderUnavailableException>(() => control.ForRequest(true));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ExplicitOverrideWorksWhenMetadataIsUnavailable()
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));
        var provider = Provider(ProviderTypes.Vllm) with
        {
            ConfigurationJson = """{"thinkingKeyword":"reasoning_effort","thinkingOnValue":"\"high\"","thinkingOffValue":"\"none\"","thinkingTopLevel":true}"""
        };
        var control = await discovery.ResolveAsync(provider, CancellationToken.None);
        var payload = new Dictionary<string, object?>();
        control.ForRequest(false).Apply(payload, false);
        Assert.Equal("none", ((JsonElement)payload["reasoning_effort"]!).GetString());
        Assert.Equal(["off", "on"], await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("{}", "Unqualified")]
    [InlineData("""{"vllmRenderer":""}""", "Unqualified")]
    [InlineData("""{"vllmRenderer":" \t "}""", "Unqualified")]
    [InlineData("""{"vllmRenderer":"hf"}""", "Hf")]
    [InlineData("""{"vllmRenderer":"kimi_k3"}""", "NativeK3")]
    public async Task ExplicitVllmPreparationSurvivesUnavailableMetadata(string configuration, string expected)
    {
        using var json = JsonDocument.Parse(configuration);
        Assert.True(ThinkingControlDiscovery.ValidateConfiguration(json.RootElement, out _));
        var discovery = new ThinkingControlDiscovery(new AsyncFactory((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var profile = await discovery.ResolveProfileAsync(Provider(ProviderTypes.Vllm) with
        { ConfigurationJson = configuration }, CancellationToken.None);
        Assert.Equal(Enum.Parse<VllmPromptPreparation>(expected), profile.PromptPreparation);
        Assert.Empty(profile.SupportedSelections);
        Assert.Null(profile.Toggle.Keyword);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"auto\"")]
    [InlineData("\"HF\"")]
    [InlineData("\" hf \"")]
    [InlineData("\"\\uD800\"")]
    public async Task InvalidVllmPreparationFailsBeforeNetwork(string value)
    {
        var configuration = "{\"vllmRenderer\":" + value + "}";
        using var json = JsonDocument.Parse(configuration);
        Assert.False(ThinkingControlDiscovery.ValidateConfiguration(json.RootElement, out var error));
        Assert.Contains("vllmRenderer", error);
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(_ => { requests++; return "{}"; }));
        await Assert.ThrowsAsync<ProviderProtocolException>(() => discovery.ResolveProfileAsync(
            Provider(ProviderTypes.Vllm) with { ConfigurationJson = configuration }, CancellationToken.None));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task PreparationDeclarationIsPinnedAndPartitionsSharedCache()
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(_ => { requests++; return "{}"; }));
        var hf = Provider(ProviderTypes.Vllm) with { ConfigurationJson = """{"vllmRenderer":"hf"}""" };
        var native = hf with { ConfigurationJson = """{"vllmRenderer":"kimi_k3"}""" };
        var hfProfile = await discovery.ResolveProfileAsync(hf, CancellationToken.None);
        Assert.Equal(VllmPromptPreparation.Hf, hfProfile.PromptPreparation);
        Assert.Equal(VllmPromptPreparation.NativeK3,
            (await discovery.ResolveProfileAsync(native, CancellationToken.None)).PromptPreparation);
        Assert.Same(hfProfile, await discovery.ResolveProfileAsync(hf, CancellationToken.None));
        Assert.Same(hfProfile, await discovery.ResolveProfileAsync(hf with { }, CancellationToken.None));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task HfDeclarationCannotExpandPinnedHarmonyCountingSupport()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request => request.Method == HttpMethod.Get
            ? JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.GptOssTemplate })
            : "{\"tokens\":[1]}"));
        var profile = await discovery.ResolveProfileAsync(Provider(ProviderTypes.Vllm) with
        { ConfigurationJson = """{"vllmRenderer":"hf"}""" }, CancellationToken.None);
        Assert.Equal(VllmPromptPreparation.Hf, profile.PromptPreparation);
        Assert.False(profile.SupportsExactChatCounting);
        Assert.True(profile.RequiresNativeHarmonyReplay);
        Assert.Equal(["low", "medium", "high"], profile.SupportedSelections);
    }

    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.TensorFold)]
    public async Task VllmPreparationCannotQualifyOtherBackends(string type)
    {
        var discovery = new ThinkingControlDiscovery(new AsyncFactory((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var profile = await discovery.ResolveProfileAsync(Provider(type) with
        { ConfigurationJson = """{"vllmRenderer":"hf"}""" }, CancellationToken.None);
        Assert.Equal(VllmPromptPreparation.Unqualified, profile.PromptPreparation);
    }

    [Theory]
    [InlineData("{\"thinkingKeyword\":\"messages\",\"thinkingOnValue\":\"true\",\"thinkingOffValue\":\"false\",\"thinkingTopLevel\":true}")]
    [InlineData("{\"thinkingKeyword\":\"thinking\",\"thinkingOnValue\":\"[]\",\"thinkingOffValue\":\"false\"}")]
    [InlineData("{\"thinkingKeyword\":\"thinking\"}")]
    [InlineData("""{"thinkingKeyword":"thinking_budget","thinkingOnValue":"1","thinkingOffValue":"1.0"}""")]
    [InlineData("""{"thinkingKeyword":"reasoning_effort","thinkingOnValue":"true","thinkingOffValue":"false","thinkingTopLevel":true}""")]
    [InlineData("""{"thinkingKeyword":"thinking_budget","thinkingOnValue":"1.5","thinkingOffValue":"0","thinkingTopLevel":true}""")]
    [InlineData("""{"thinkingKeyword":"thinking_token_budget","thinkingOnValue":"2147483648","thinkingOffValue":"0","thinkingTopLevel":true}""")]
    [InlineData("""{"thinkingKeyword":"thinking_budget_tokens","thinkingOnValue":"-2","thinkingOffValue":"0","thinkingTopLevel":true}""")]
    [InlineData("""{"thinkingKeyword":"thinking_budget","thinkingOnValue":"-1","thinkingOffValue":"0","thinkingTopLevel":true}""")]
    [InlineData("""{"thinkingKeyword":"thinking_token_budget","thinkingOnValue":"128","thinkingOffValue":"-1","thinkingTopLevel":true}""")]
    [InlineData("""{"thinkingKeyword":"thinking_token_budget","thinkingOnValue":"0","thinkingOffValue":"128","thinkingTopLevel":true}""")]
    [InlineData("""{"thinkingKeyword":"reasoning_budget","thinkingOnValue":"128","thinkingOffValue":"0","thinkingTopLevel":true}""")]
    public void InvalidOverridesFailValidation(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.False(ThinkingControlDiscovery.ValidateConfiguration(document.RootElement, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void IdentifierMustNotContainTrailingNewline()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        { thinkingKeyword = "thinking\n", thinkingOnValue = "true", thinkingOffValue = "false" }));
        Assert.False(ThinkingControlDiscovery.ValidateConfiguration(json.RootElement, out _));
    }

    [Theory]
    [InlineData("thinking_token_budget", "128", "0")]
    [InlineData("thinking_token_budget", "-1", "0")]
    [InlineData("thinking_budget_tokens", "-1", "0")]
    public void TokenBudgetsCannotAdvertiseCompleteBinaryModeControls(string keyword, string on, string off)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        { thinkingKeyword = keyword, thinkingOnValue = on, thinkingOffValue = off, thinkingTopLevel = true }));
        Assert.False(ThinkingControlDiscovery.ValidateConfiguration(json.RootElement, out var error));
        Assert.Contains("Token budgets", error);
    }

    [Fact]
    public async Task SnapshotPinsProfileAndNewSnapshotsRefreshAfterExpiry()
    {
        var time = new Clock();
        var available = true;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                && kwargs.GetProperty("enable_thinking").GetBoolean();
            return available ? Envelope(enabled ? 1 : 0) : "{}";
        }), timeProvider: time);
        var provider = Provider(ProviderTypes.TensorFold);
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);
        available = false;
        time.Elapsed += TimeSpan.FromMinutes(11);
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);
        Assert.Null((await discovery.ResolveAsync(provider with { }, CancellationToken.None)).Keyword);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportFailureKeepsTheLastValidatedProfileUntilARefreshAnswers(bool renderProbesOnly)
    {
        var time = new Clock();
        HttpStatusCode? failure = null;
        var answer = true;
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, _) =>
        {
            Interlocked.Increment(ref requests);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var render = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs);
            // Metadata may answer while the following render probes fail in transport.
            if (failure is { } status && (render || !renderProbesOnly)) return new HttpResponseMessage(status);
            if (!answer) return Response("{}");
            return Response(Envelope(render && kwargs.GetProperty("enable_thinking").GetBoolean() ? 1 : 0));
        }), timeProvider: time);
        var provider = Provider(ProviderTypes.TensorFold);
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);

        failure = HttpStatusCode.ServiceUnavailable;
        time.Elapsed += TimeSpan.FromMinutes(11);
        var before = requests;
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider with { }, CancellationToken.None)).Keyword);
        // One failed metadata request, or answered metadata then one failed render.
        Assert.Equal(before + (renderProbesOnly ? 2 : 1), requests);
        // The kept profile is retried only after the short failure lifetime.
        var refreshed = requests;
        time.Elapsed += TimeSpan.FromSeconds(30);
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider with { }, CancellationToken.None)).Keyword);
        Assert.Equal(refreshed, requests);

        // A refresh that answers replaces the kept profile, even with "unknown".
        failure = null;
        answer = false;
        time.Elapsed += TimeSpan.FromSeconds(31);
        Assert.Null((await discovery.ResolveAsync(provider with { }, CancellationToken.None)).Keyword);
    }

    [Fact]
    public async Task IncreasedRequestTimeoutDoesNotReuseTimeoutDerivedUnknown()
    {
        var shortProbeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadataRequests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                if (Interlocked.Increment(ref metadataRequests) == 1)
                {
                    shortProbeEntered.TrySetResult();
                    await blocked.Task.WaitAsync(token);
                }
                return Response(JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.Qwen3Template }));
            }
            return Response("{\"tokens\":[1]}");
        }));
        var shortDeadline = Provider(ProviderTypes.Vllm) with { RequestTimeout = TimeSpan.FromMilliseconds(10) };
        var first = discovery.ResolveProfileAsync(shortDeadline, CancellationToken.None);
        await shortProbeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty((await first).SupportedSelections);
        Assert.Empty((await discovery.ResolveProfileAsync(shortDeadline with { }, CancellationToken.None)).SupportedSelections);
        Assert.Equal(1, Volatile.Read(ref metadataRequests));

        var longerDeadline = shortDeadline with { RequestTimeout = TimeSpan.FromSeconds(10) };
        Assert.Equal(["off", "on"],
            (await discovery.ResolveProfileAsync(longerDeadline, CancellationToken.None)).SupportedSelections);
        Assert.Equal(2, Volatile.Read(ref metadataRequests));
        Assert.Empty((await discovery.ResolveProfileAsync(shortDeadline, CancellationToken.None)).SupportedSelections);
        Assert.Equal(["off", "on"],
            (await discovery.ResolveProfileAsync(longerDeadline with { }, CancellationToken.None)).SupportedSelections);
        Assert.Equal(["off", "on"],
            (await discovery.ResolveProfileAsync(longerDeadline with { RequestTimeout = TimeSpan.FromSeconds(20) },
                CancellationToken.None)).SupportedSelections);
        Assert.Equal(2, Volatile.Read(ref metadataRequests));
    }

    [Theory]
    [InlineData(-365)]
    [InlineData(365)]
    public async Task CacheLifetimeUsesElapsedTimeIndependentOfUtcJumps(int days)
    {
        var time = new Clock();
        var available = true;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                && kwargs.GetProperty("enable_thinking").GetBoolean();
            return available ? Envelope(enabled ? 1 : 0) : "{}";
        }), timeProvider: time);
        var provider = Provider(ProviderTypes.TensorFold);
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);
        available = false;
        time.Now += TimeSpan.FromDays(days);
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider with { }, CancellationToken.None)).Keyword);
        time.Elapsed += TimeSpan.FromMinutes(11);
        Assert.Null((await discovery.ResolveAsync(provider with { }, CancellationToken.None)).Keyword);
        Assert.Equal("enable_thinking", (await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);
    }

    [Fact]
    public async Task CallerCancellationIsNeverCachedAsUnknown()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(_ => "{}"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ResolveProfileAsync(
            Provider(ProviderTypes.Vllm), cancellation.Token));
    }

    [Fact]
    public async Task ProvidersDoNotBlockEachOtherAndCancellationAllowsRetry()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            if (request.RequestUri!.Host == "slow")
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return Response("{}");
        }));
        var slow = Provider(ProviderTypes.Vllm) with { BaseUrl = new Uri("http://slow/") };
        using var cancellation = new CancellationTokenSource();
        var pending = discovery.ResolveAsync(slow, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null((await discovery.ResolveAsync(Provider(ProviderTypes.Vllm), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2))).Keyword);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        using var retry = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ResolveAsync(slow, retry.Token));
    }

    [Fact]
    public async Task EquivalentConcurrentSnapshotsShareOneBoundedDiscovery()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            Interlocked.Increment(ref requests);
            if (request.Method == HttpMethod.Get)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Response(JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.Qwen3Template }));
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var enabled = body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean();
            return Response(JsonSerializer.Serialize(new { tokens = new[] { enabled ? 1 : 0 } }));
        }));
        var provider = Provider(ProviderTypes.Vllm);
        var first = discovery.ResolveAsync(provider, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = discovery.ResolveAsync(provider with { }, CancellationToken.None);
        release.TrySetResult();
        Assert.All(await Task.WhenAll(first, second), control => Assert.Equal("enable_thinking", control.Keyword));
        Assert.Equal(5, requests);
    }

    [Fact]
    public async Task SaturatedCacheFailsExplicitlyAndRecoversAfterCancellation()
    {
        const int capacity = 256;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var block = true;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (_, token) =>
        {
            if (Interlocked.Increment(ref requests) == capacity) entered.TrySetResult();
            if (block) await Task.Delay(Timeout.Infinite, token);
            return Response("{}");
        }));
        using var cancellation = new CancellationTokenSource();
        var pending = Enumerable.Range(0, capacity).Select(_ =>
            discovery.ResolveAsync(Provider(ProviderTypes.Vllm), cancellation.Token)).ToArray();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
                discovery.ResolveAsync(Provider(ProviderTypes.Vllm), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Contains("capacity is busy", error.Message, StringComparison.Ordinal);
            Assert.Equal(capacity, Volatile.Read(ref requests));
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(pending));
        }
        block = false;
        Assert.Null((await discovery.ResolveAsync(Provider(ProviderTypes.Vllm), CancellationToken.None)).Keyword);
        Assert.True(Volatile.Read(ref requests) > capacity);
    }

    [Fact]
    public async Task SaturatedCacheNeverGrantsConfiguredOffAndRetryEnforcesPinnedModel()
    {
        const int capacity = 256;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadataRequests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            if (request.Method != HttpMethod.Get) return Response("{\"tokens\":[1]}");
            if (Interlocked.Increment(ref metadataRequests) == capacity) entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Response(JsonSerializer.Serialize(new
            {
                chat_template = request.RequestUri!.Host == "overflow"
                    ? ProviderThinkingFixtures.GptOssTemplate : ProviderThinkingFixtures.Qwen3Template
            }));
        }));
        var residents = Enumerable.Range(0, capacity).Select(_ => Provider(ProviderTypes.Vllm)).ToArray();
        var pending = residents.Select(provider => discovery.ResolveAsync(provider, CancellationToken.None)).ToArray();
        var overflow = Provider(ProviderTypes.Vllm) with
        {
            BaseUrl = new Uri("http://overflow/"),
            ConfigurationJson = """{"thinkingKeyword":"enable_thinking","thinkingOnValue":"true","thinkingOffValue":"false"}"""
        };
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
                discovery.ResolveAsync(overflow, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Contains("capacity is busy", error.Message, StringComparison.Ordinal);
            Assert.Equal(capacity, Volatile.Read(ref metadataRequests));
            release.TrySetResult();
            Assert.All(await Task.WhenAll(pending), control => Assert.Equal("enable_thinking", control.Keyword));
            var cached = await Task.WhenAll(residents.Select(provider =>
                discovery.ResolveAsync(provider with { }, CancellationToken.None)));
            Assert.All(cached, control => Assert.Equal("enable_thinking", control.Keyword));
            Assert.Equal(capacity, Volatile.Read(ref metadataRequests));
            await Assert.ThrowsAsync<ProviderProtocolException>(() => discovery.ResolveAsync(overflow, CancellationToken.None));
            Assert.Equal(capacity + 1, Volatile.Read(ref metadataRequests));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(pending);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedMetadataOrRenderingCannotAdvertiseSupport(bool metadata)
    {
        var oversized = JsonSerializer.Serialize(new { prompt = new string('x', OpenAiCompatibleContextService.MaxMetadataResponseBytes + 1) });
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
            (request.Method == HttpMethod.Get) == metadata ? oversized
                : request.Method == HttpMethod.Get ? JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.Qwen3Template }) : "{}"));
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(Provider(ProviderTypes.LlamaCpp), CancellationToken.None));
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
            if (fail) { cancellation.Cancel(); throw new HttpRequestException("Transport failure after cancellation."); }
            return "{}";
        }));
        var provider = Provider(ProviderTypes.Vllm);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ResolveAsync(provider, cancellation.Token));
        fail = false;
        var before = requests;
        Assert.Null((await discovery.ResolveAsync(provider, CancellationToken.None)).Keyword);
        Assert.True(requests > before);
    }

    private const string FlashNextHash = "c3cf9e34abf4f9e36c2d72165aa9c132d3e2a725b6c2586aaa3a8af9d7a81041";
    private static string Envelope(int token, string[]? efforts = null, bool control = true, string? fingerprint = null) =>
        JsonSerializer.Serialize(new
        {
            tokens = new[] { token },
            count = 1,
            model = "model",
            context_length = 8192,
            harness_tokenizer_version = 1,
            chat_template_sha256 = fingerprint,
            capabilities = new
            {
                thinking_control = control ? new { keyword = "enable_thinking", on_value = true, off_value = false, top_level = false } : null,
                reasoning_efforts = efforts
            }
        });

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        internal TimeSpan Elapsed;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Elapsed.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private static ProviderConfig Provider(string type) => new(Guid.NewGuid(), Guid.NewGuid(), "test", type,
        new Uri("http://localhost/"), "model", TimeSpan.FromSeconds(10), true, 0);
    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private sealed class Factory(Func<HttpRequestMessage, string> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response));
    }
    private sealed class Handler(Func<HttpRequestMessage, string> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Response(response(request)));
    }
    private sealed class AsyncFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new AsyncHandler(response));
    }
    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => response(request, token);
    }
}
