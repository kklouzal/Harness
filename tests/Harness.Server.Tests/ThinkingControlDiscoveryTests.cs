using System.Globalization;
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

    [Fact]
    public async Task SupportedBinarySelectionsSendResolvedBooleanAndCacheOneProfile()
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            requests++;
            Assert.Equal("/v1/tokenize", request.RequestUri!.AbsolutePath);
            Assert.NotNull(request.Content!.Headers.ContentLength);
            Assert.False(request.Headers.TransferEncodingChunked == true);
            using var body = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                && kwargs.GetProperty("enable_thinking").GetBoolean();
            return Envelope(enabled ? 1 : 0);
        }));
        var provider = Provider(ProviderTypes.TensorFold);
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
        // The metadata, one render of earlier reasoning (the server does not say whether its template keeps it), and the four that prove the switch.
        Assert.Equal(6, count);
    }

    // A served template grants no controls and needs no render probes; operators configure HTTP providers' controls.
    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.LlamaCpp)]
    public async Task ServedTemplateGrantsNoThinkingControls(string type)
    {
        foreach (var template in new[] { ProviderThinkingFixtures.Qwen3Template, ProviderThinkingFixtures.GptOssTemplate })
        {
            var requests = 0;
            var discovery = new ThinkingControlDiscovery(new Factory(request =>
            {
                requests++;
                // vLLM is asked to render one conversation, to see whether its template keeps earlier reasoning.
                if (request.RequestUri!.AbsolutePath == "/tokenize") return "{\"count\":1,\"token_strs\":null}";
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(type == ProviderTypes.Vllm ? "/tokenizer_info" : "/props", request.RequestUri.AbsolutePath);
                return JsonSerializer.Serialize(new { chat_template = template });
            }));
            var profile = await discovery.ResolveProfileAsync(Provider(type), CancellationToken.None);
            Assert.Empty(profile.SupportedSelections);
            Assert.Null(profile.ReasoningReplayField);
            await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
                discovery.ResolveSelectionAsync(Provider(type), "on", CancellationToken.None));
            Assert.Equal(type == ProviderTypes.Vllm ? 4 : 2, requests);
        }
    }

    // A template that keeps the reasoning of earlier turns, by itself or with its own switch, gets it back with every request.
    [Theory]
    [InlineData(ProviderTypes.Vllm, true, null, "", "reasoning")]
    [InlineData(ProviderTypes.Vllm, true, "preserve_thinking", "preserve_thinking=true,clear_thinking=false", "reasoning")]
    [InlineData(ProviderTypes.Vllm, false, "clear_thinking", "preserve_thinking=true,clear_thinking=false", "reasoning")]
    [InlineData(ProviderTypes.Vllm, true, "other_switch", null, null)]
    // A server whose template keeps it only with tools (DeepSeek V4) states nothing.
    [InlineData(ProviderTypes.TensorFold, false, null, "", "reasoning_content")]
    [InlineData(ProviderTypes.TensorFold, true, "preserve_thinking", "preserve_thinking=true,clear_thinking=false", "reasoning_content")]
    [InlineData(ProviderTypes.TensorFold, true, "other_switch", null, "reasoning_content")]
    // Gemma 4 keeps the reasoning of steps with tool calls alone; a template may do so without a switch.
    [InlineData(ProviderTypes.TensorFold, true, "preserve_thinking", "preserve_thinking=true,clear_thinking=false", "reasoning_content", true)]
    [InlineData(ProviderTypes.Vllm, false, "preserve_thinking", "preserve_thinking=true,clear_thinking=false", "reasoning", true)]
    [InlineData(ProviderTypes.Vllm, false, null, "", "reasoning", true)]
    public async Task ATemplatesOwnSwitchForEarlierReasoningIsFoundByRendering(string type, bool metadata, string? needed, string? sent, string? field,
        bool stepsAlone = false)
    {
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/tokenizer_info")
                return metadata ? Response("{}") : new HttpResponseMessage(HttpStatusCode.NotFound);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            // The rendered text of a template that drops earlier reasoning unless its own switch asks for it.
            var kept = needed is null || root.TryGetProperty("chat_template_kwargs", out var arguments) && arguments.TryGetProperty(needed, out var value)
                && value.GetBoolean() == (needed != "clear_thinking");
            var text = string.Concat(root.GetProperty("messages").EnumerateArray().Select(message =>
                (kept && (!stepsAlone || message.TryGetProperty("tool_calls", out _))
                    && message.TryGetProperty(field ?? "reasoning", out var reasoning) ? reasoning.GetString() : "")
                + (message.TryGetProperty("content", out var content) ? content.ToString() : "")));
            Assert.False(root.TryGetProperty("max_tokens", out _));
            return type == ProviderTypes.Vllm
                ? Response(JsonSerializer.Serialize(new { count = 1, token_strs = text.Select(character => character.ToString()) }))
                : Response(JsonSerializer.Serialize(new
                {
                    count = 1,
                    model = "model",
                    context_length = 8192,
                    harness_tokenizer_version = 1,
                    tokens = new[] { 1 },
                    prompt = text,
                    capabilities = metadata ? (object)new { reasoning_replay_field = "reasoning_content", preserve_reasoning = false } : new { }
                }));
        }));
        var profile = await discovery.ResolveProfileAsync(Provider(type), CancellationToken.None);

        Assert.Equal(field, profile.ReasoningReplayField);
        Assert.Equal(sent is not null ? ProviderReasoningReplayPolicy.Preserve
            : field is null ? ProviderReasoningReplayPolicy.Unknown : ProviderReasoningReplayPolicy.CurrentUserTurn, profile.ReplayPolicy);
        // Generation and every counting request carry the same switches.
        HarnessMessage[] messages = [HarnessMessage.User("Go."), HarnessMessage.Assistant("Done.", [], "because"), HarnessMessage.User("Again.")];
        foreach (var bytes in new[]
        {
            OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, true, 32, tools: [], thinkingProfile: profile),
            OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("model", messages, "auto", tools: [], thinkingProfile: profile),
            OpenAiCompatibleRequestBuilder.SerializePlainChatRequest("model", messages, 1, thinkingProfile: profile)
        })
        {
            using var request = JsonDocument.Parse(bytes);
            Assert.Equal(sent ?? "", request.RootElement.TryGetProperty("chat_template_kwargs", out var arguments)
                ? string.Join(',', arguments.EnumerateObject().OrderByDescending(property => property.Name, StringComparer.Ordinal)
                    .Select(property => property.Name + "=" + property.Value.GetRawText())) : "");
            Assert.Equal(sent is not null, request.RootElement.GetProperty("messages")[1].TryGetProperty(field ?? "reasoning", out _));
        }
    }

    // A template that writes the server's day at the start of the prompt changes every prompt at midnight. Its argument for the day is
    // found by rendering, with one request more, and only where a day is written. Nothing is found where a template writes the day and
    // takes none (gpt-oss), or always the same one (Llama 3.3; llama.cpp gives that one the day itself).
    [Theory]
    [InlineData(ProviderTypes.LlamaCpp, "current_date", "yyyy-MM-dd", true, 2)]
    [InlineData(ProviderTypes.LlamaCpp, "date_string", "dd MMM yyyy", true, 2)]
    [InlineData(ProviderTypes.LlamaCpp, "conversation_start_date", "yyyy-MM-dd", true, 2)]
    [InlineData(ProviderTypes.LlamaCpp, null, "yyyy-MM-dd", false, 1)]
    [InlineData(ProviderTypes.LlamaCpp, null, null, false, 1)]
    [InlineData(ProviderTypes.Vllm, "current_date", "yyyy-MM-dd", true, 3)]
    [InlineData(ProviderTypes.Vllm, "date_string", "dd MMM yyyy", true, 3)]
    [InlineData(ProviderTypes.Vllm, "date_string", "'26 Jul 2024'", false, 2)]
    [InlineData(ProviderTypes.Vllm, null, "yyyy-MM-dd", false, 3)]
    [InlineData(ProviderTypes.Vllm, null, null, false, 2)]
    [InlineData(ProviderTypes.TensorFold, "current_date", "yyyy-MM-dd", true, 2)]
    [InlineData(ProviderTypes.TensorFold, "date_string", "dd MMM yyyy", true, 2)]
    [InlineData(ProviderTypes.TensorFold, "conversation_start_date", "yyyy-MM-dd", true, 2)]
    [InlineData(ProviderTypes.TensorFold, null, "yyyy-MM-dd", false, 2)]
    [InlineData(ProviderTypes.TensorFold, null, null, false, 1)]
    public async Task ATemplatesArgumentForTheDayIsFoundByRendering(string type, string? argument, string? writes, bool found, int expected)
    {
        var clock = new Clock { Now = new(2026, 11, 8, 23, 30, 0, TimeSpan.Zero) };
        // The server's own time zone is ahead.
        var serverDay = new DateOnly(2026, 11, 9);
        var written = writes is null ? "not told" : serverDay.ToString(writes, CultureInfo.InvariantCulture);
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            requests++;
            if (request.Method == HttpMethod.Get)
                return Response(type == ProviderTypes.Vllm ? "{}" : JsonSerializer.Serialize(new
                {
                    chat_template = argument is null ? "{{ 'Current date: ' + strftime_now('%Y-%m-%d') }}"
                        : "{%- set day = " + argument + " | default(strftime_now('%Y-%m-%d')) -%}",
                    chat_template_caps = new { supports_preserve_reasoning = true }
                }));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            Assert.False(root.TryGetProperty("max_tokens", out _));
            // As in a run. Some templates write the day only in a prompt without a system message.
            Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
            var text = "Current date: " + (argument is not null && root.TryGetProperty("chat_template_kwargs", out var arguments)
                    && arguments.TryGetProperty(argument, out var given) ? given.GetString() : written) + ". "
                + string.Concat(root.GetProperty("messages").EnumerateArray().Select(message =>
                    message.TryGetProperty("reasoning", out var reasoning) ? reasoning.GetString() : ""));
            return Response(type switch
            {
                ProviderTypes.LlamaCpp => JsonSerializer.Serialize(new { prompt = text }),
                // Pieces of a tokenizer that marks a space with a character of its own.
                ProviderTypes.Vllm => JsonSerializer.Serialize(new
                { count = 1, token_strs = text.Replace(' ', (char)0x120).Select(character => character.ToString()) }),
                _ => JsonSerializer.Serialize(new
                {
                    count = 1,
                    model = "model",
                    context_length = 8192,
                    harness_tokenizer_version = 1,
                    tokens = new[] { 1 },
                    prompt = text,
                    capabilities = new { reasoning_replay_field = "reasoning_content", preserve_reasoning = true }
                })
            });
        }), timeProvider: clock);

        var profile = await discovery.ResolveProfileAsync(Provider(type), CancellationToken.None);

        Assert.Equal(expected, requests);
        Assert.Equal(ProviderReasoningReplayPolicy.Preserve, profile.ReplayPolicy);
        Assert.Equal(found ? argument : null, profile.Date?.Argument);
        // Today's day in the form the template writes it: a context that began today keeps the prompt it had.
        if (found) Assert.Equal(written, profile.Date!.Text(serverDay));
    }

    [Theory]
    // Rendering would make a sleeping server load its model again; its template's source answers.
    [InlineData("current_date | default(strftime_now('%Y-%m-%d'))", true, HttpStatusCode.OK, "current_date", 1)]
    // A field of a message is not an argument (MiniMax).
    [InlineData("messages[0].current_date", false, HttpStatusCode.OK, null, 1)]
    // A template may refuse the request; the server is up, and what it said about itself stands.
    [InlineData("current_date | default(strftime_now('%Y-%m-%d'))", false, HttpStatusCode.InternalServerError, null, 2)]
    public async Task LlamaCppsTemplateSourceShowsWhetherToRender(string expression, bool sleeping, HttpStatusCode rendering, string? found, int expected)
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory((request, _) =>
        {
            requests++;
            return Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(rendering) { Content = new StringContent("{\"prompt\":\"Current date: 2026-11-08.\"}", Encoding.UTF8, "application/json") }
                : Response(JsonSerializer.Serialize(new
                {
                    chat_template = "{{ " + expression + " }}",
                    is_sleeping = sleeping,
                    chat_template_caps = new { supports_preserve_reasoning = true }
                })));
        }));
        var profile = await discovery.ResolveProfileAsync(Provider(ProviderTypes.LlamaCpp), CancellationToken.None);
        Assert.Equal(found, profile.Date?.Argument);
        Assert.Equal(ProviderReasoningReplayPolicy.Preserve, profile.ReplayPolicy);
        Assert.Equal(expected, requests);
    }

    // The day goes to the template with every kind of request of a conversation, and only where a status tells the model today's date.
    [Fact]
    public void TheDayAContextBeganGoesWithEveryRequestThatTellsToday()
    {
        var profile = ProviderThinkingProfile.Unknown with { Date = PromptDate.Known.Single(date => date.Argument == "date_string") };
        var instruction = HarnessMessage.Instruction("Policy.");
        var dated = instruction.WithContextDay(new DateOnly(2026, 11, 7));
        var user = HarnessMessage.User("Go.");
        foreach (var (messages, dates, sent) in new (HarnessMessage[], bool, string?)[]
        {
            ([dated, HarnessMessage.PersistedRuntimeStatus("status"), user], true, "07 Nov 2026"),
            ([dated.WithContent("Another policy."), user.WithRuntimeStatus("status").WithSource(Guid.NewGuid())], true, "07 Nov 2026"),
            ([dated, user], true, null),
            ([instruction, user.WithRuntimeStatus("status")], true, null),
            ([dated, user.WithRuntimeStatus("status")], false, null)
        })
            foreach (var bytes in Requests(messages, dates ? profile : ProviderThinkingProfile.Unknown))
            {
                using var request = JsonDocument.Parse(bytes);
                Assert.Equal(sent, request.RootElement.TryGetProperty("chat_template_kwargs", out var arguments)
                    ? arguments.GetProperty("date_string").GetString() : null);
            }

        static byte[][] Requests(HarnessMessage[] messages, ProviderThinkingProfile profile) =>
        [
            OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, true, 32, tools: [], thinkingProfile: profile),
            OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages, tools: [], thinkingProfile: profile),
            OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("model", messages, "auto", tools: [], thinkingProfile: profile),
            OpenAiCompatibleRequestBuilder.SerializePlainChatRequest("model", messages, 1, thinkingProfile: profile)
        ];
    }

    // llama.cpp sets its template's own switch for this one name.
    [Fact]
    public async Task LlamaCppKeepsEarlierReasoningWhereItsTemplateCan()
    {
        foreach (var supported in new[] { true, false })
        {
            var discovery = new ThinkingControlDiscovery(new Factory(request =>
            {
                Assert.Equal("/props", request.RequestUri!.AbsolutePath);
                return "{\"chat_template_caps\":{\"supports_preserve_reasoning\":" + (supported ? "true" : "false") + "}}";
            }));
            var profile = await discovery.ResolveProfileAsync(Provider(ProviderTypes.LlamaCpp), CancellationToken.None);
            Assert.Equal(supported ? ProviderReasoningReplayPolicy.Preserve : ProviderReasoningReplayPolicy.Unknown, profile.ReplayPolicy);
            using var request = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(
                [HarnessMessage.User("Go."), HarnessMessage.Assistant("Done.", [], "because"), HarnessMessage.User("Again.")], tools: [], thinkingProfile: profile));
            Assert.Equal(supported, request.RootElement.TryGetProperty("chat_template_kwargs", out var arguments)
                && arguments.GetProperty("preserve_reasoning").GetBoolean());
            Assert.Equal(supported, request.RootElement.GetProperty("messages")[1].TryGetProperty("reasoning_content", out _));
        }
    }

    // llama.cpp renders its listed levels itself, so one metadata read is the whole discovery.
    [Fact]
    public async Task LlamaCppEffortLevelsNeedNoRenderProbes()
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/props", request.RequestUri!.AbsolutePath);
            return """{"chat_template_caps":{"supports_tools":true,"reasoning_effort_levels":["low","medium","high","xhigh"],"reasoning_effort_rejected":["minimal","max"]}}""";
        }));
        var provider = Provider(ProviderTypes.LlamaCpp);
        Assert.Equal(["low", "medium", "high", "xhigh"], await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        var payload = new Dictionary<string, object?>();
        (await discovery.ResolveSelectionAsync(provider, "medium", CancellationToken.None)).Apply(payload, true);
        Assert.Equal("medium", ((JsonElement)Assert.Single(payload).Value!).GetString());
        foreach (var unavailable in new[] { "off", "none", "minimal", "max" })
            await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
                discovery.ResolveSelectionAsync(provider, unavailable, CancellationToken.None));
        Assert.Equal(1, requests);
    }

    // An override's "on" may be saved in conversations from before the server listed efforts: it stays selectable.
    [Fact]
    public async Task LlamaCppOverrideKeepsItsOnChoiceBesideAdvertisedEfforts()
    {
        var discovery = new ThinkingControlDiscovery(new Factory(_ =>
            """{"chat_template_caps":{"reasoning_effort_levels":["low","high"]}}"""));
        var provider = Provider(ProviderTypes.LlamaCpp) with { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        Assert.Equal(["off", "on", "low", "high"], await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        foreach (var (selection, enabled, effort) in new[] { ("on", true, null), ("off", false, null), ("low", true, "low") })
        {
            var payload = new Dictionary<string, object?>();
            (await discovery.ResolveSelectionAsync(provider, selection, CancellationToken.None)).Apply(payload, true);
            var kwargs = Assert.IsType<Dictionary<string, object?>>(payload["chat_template_kwargs"]);
            Assert.Equal(enabled, ((JsonElement)kwargs["enable_thinking"]!).GetBoolean());
            Assert.Equal(effort, payload.TryGetValue("reasoning_effort", out var sent) ? ((JsonElement)sent!).GetString() : null);
        }
    }

    [Fact]
    public async Task DistinctArbitraryInterpolationDoesNotEstablishModelSupport()
    {
        var requests = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            requests++;
            if (request.RequestUri!.AbsolutePath == "/tokenize") return "{}";
            Assert.Equal(HttpMethod.Get, request.Method);
            return "{\"chat_template\":\"{{ reasoning_effort }} {{ enable_thinking }}\"}";
        }));
        var provider = Provider(ProviderTypes.Vllm) with { Model = "Qwen3.8-Flash-Next" };
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => discovery.ResolveSelectionAsync(provider, "high", CancellationToken.None));
        Assert.Equal(2, requests);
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
                efforts: ["low", "medium", "xhigh"], aliases: FlashNextAliases);
        }));
        var provider = Provider(ProviderTypes.TensorFold);
        Assert.Equal(["off", "low", "medium", "xhigh"], await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        var payload = new Dictionary<string, object?>();
        (await discovery.ResolveSelectionAsync(provider, "high", CancellationToken.None)).Apply(payload, true);
        Assert.Equal("xhigh", ((JsonElement)payload["reasoning_effort"]!).GetString());
    }

    // The launcher's declared facts, through the real metadata and render probes against the /v1/tokenize response shape.
    [Fact]
    public async Task TensorFoldLauncherFactsBecomeUsableSelections()
    {
        const string capabilities = """{"structured_output":true,"vision":true,"video":true,"reasoning_efforts":[],"thinking_control":{"keyword":"enable_thinking","on_value":true,"off_value":false,"top_level":false},"preserve_reasoning":false,"reasoning_replay_field":"reasoning_content"}""";
        var rendered = new List<bool?>();
        var replayProbes = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            Assert.Equal("/v1/tokenize", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            // The one render that looks for a switch asks for the text alone; this template has none.
            if (!body.RootElement.TryGetProperty("return_tokens", out _))
            { replayProbes++; return """{"count":1,"model":"model","context_length":8192,"harness_tokenizer_version":1,"prompt":"Go on."}"""; }
            Assert.True(body.RootElement.GetProperty("return_tokens").GetBoolean());
            bool? enabled = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                ? kwargs.GetProperty("enable_thinking").GetBoolean() : null;
            rendered.Add(enabled);
            return $$"""{"count":1,"model":"model","context_length":8192,"harness_tokenizer_version":1,"tokens":[{{(enabled == true ? 1 : 0)}}],"capabilities":{{capabilities}}}""";
        }));

        var profile = await discovery.ResolveProfileAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None);

        Assert.Equal(new bool?[] { null, false, false, true, true }, rendered);
        Assert.Equal(1, replayProbes);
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
            Envelope(1, efforts: ["low", "medium", "xhigh"], aliases: FlashNextAliases)));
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
                efforts: ["low", "medium", "xhigh"], aliases: FlashNextAliases);
        }));
        var profile = await discovery.ResolveProfileAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None);
        Assert.Equal(["off", "low", "medium"], profile.SupportedSelections);
        Assert.False(profile.ReasoningEffortAliases!.ContainsKey("high"));
        Assert.False(profile.ReasoningEffortAliases.ContainsKey("max"));
        Assert.Equal("low", profile.ReasoningEffortAliases["minimal"]);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("empty")]
    [InlineData("negative")]
    [InlineData("fraction")]
    [InlineData("text")]
    public async Task InvalidRenderingCannotAdvertiseAControl(string malformed)
    {
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            if (!body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)) return Envelope(1);
            var token = kwargs.GetProperty("enable_thinking").GetBoolean() ? "1" : "2";
            var envelope = Envelope(1);
            return malformed switch
            {
                "duplicate" => envelope.Insert(1, "\"tokens\":[" + token + "],"),
                "empty" => envelope.Replace("\"tokens\":[1]", "\"tokens\":[]", StringComparison.Ordinal),
                "negative" => envelope.Replace("\"tokens\":[1]", "\"tokens\":[-" + token + "]", StringComparison.Ordinal),
                "fraction" => envelope.Replace("\"tokens\":[1]", "\"tokens\":[" + token + ".5]", StringComparison.Ordinal),
                "text" => envelope.Replace("\"tokens\":[1]", "\"tokens\":[\"" + token + "\"]", StringComparison.Ordinal),
                _ => throw new InvalidOperationException("Unknown fixture")
            };
        }));
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None));
    }

    [Fact]
    public async Task StableOnAndUnstableOffCannotEstablishToggle()
    {
        var count = 0;
        var discovery = new ThinkingControlDiscovery(new Factory(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var enabled = !body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                || kwargs.GetProperty("enable_thinking").GetBoolean();
            return Envelope(enabled ? 1 : ++count + 1);
        }));
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None));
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
        Assert.Equal(2, requests);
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
        Assert.Equal(2, requests);
    }

    // An override keeps its choices while the server gives no answer; the levels and media support the answer would add
    // are read again after the short lifetime, as for a provider without an override.
    [Fact]
    public async Task AnOverrideReadWithoutAnAnswerIsRefreshedAfterTheShortLifetime()
    {
        var time = new Clock();
        var answers = false;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory((_, _) => answers
            ? Task.FromResult(Response("""{"chat_template_caps":{"reasoning_effort_levels":["low","high"]}}"""))
            : throw new TaskCanceledException("no answer in time")), timeProvider: time);
        var provider = Provider(ProviderTypes.LlamaCpp) with { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        Assert.Equal(["off", "on"], await discovery.ResolveReasoningEffortsAsync(provider, CancellationToken.None));
        answers = true;
        // A run's own snapshot keeps its profile; the next one reads again.
        time.Elapsed += TimeSpan.FromSeconds(59);
        Assert.Equal(["off", "on"], await discovery.ResolveReasoningEffortsAsync(provider with { }, CancellationToken.None));
        time.Elapsed += TimeSpan.FromSeconds(2);
        Assert.Equal(["off", "on", "low", "high"], await discovery.ResolveReasoningEffortsAsync(provider with { }, CancellationToken.None));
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
        // Two reads for each: the metadata, and one render.
        Assert.Equal(4, requests);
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
        // One failed metadata request, or answered metadata and earlier reasoning, then one failed render.
        Assert.Equal(before + (renderProbesOnly ? 3 : 1), requests);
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
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs))
                return Response(Envelope(kwargs.GetProperty("enable_thinking").GetBoolean() ? 1 : 0));
            if (!body.RootElement.TryGetProperty("return_tokens", out _)) return Response(Envelope(0));
            if (Interlocked.Increment(ref metadataRequests) == 1)
            {
                shortProbeEntered.TrySetResult();
                await blocked.Task.WaitAsync(token);
            }
            return Response(Envelope(0));
        }));
        var shortDeadline = Provider(ProviderTypes.TensorFold) with { RequestTimeout = TimeSpan.FromMilliseconds(10) };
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
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (!body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Response(Envelope(0));
            }
            return Response(Envelope(kwargs.GetProperty("enable_thinking").GetBoolean() ? 1 : 0));
        }));
        var provider = Provider(ProviderTypes.TensorFold);
        var first = discovery.ResolveAsync(provider, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = discovery.ResolveAsync(provider with { }, CancellationToken.None);
        release.TrySetResult();
        Assert.All(await Task.WhenAll(first, second), control => Assert.Equal("enable_thinking", control.Keyword));
        Assert.Equal(6, requests);
    }

    // A page waits seconds and a run up to a minute, for one and the same answer.
    [Fact]
    public async Task APageLeavesWithoutTheAnswerThatRunsWaitForAndAllHaveItAfterwards()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadataRequests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs))
                return Response(Envelope(kwargs.GetProperty("enable_thinking").GetBoolean() ? 1 : 0));
            if (!body.RootElement.TryGetProperty("return_tokens", out _)) return Response(Envelope(0));
            Interlocked.Increment(ref metadataRequests);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Response(Envelope(0));
        }));
        var provider = Provider(ProviderTypes.TensorFold);
        var first = discovery.ResolveProfileAsync(provider, CancellationToken.None, forRun: true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = discovery.ResolveProfileAsync(provider with { }, CancellationToken.None, forRun: true);
        using var stop = new CancellationTokenSource();
        var stopped = discovery.ResolveProfileAsync(provider with { }, stop.Token, forRun: true);
        var page = provider with { RequestTimeout = TimeSpan.FromMilliseconds(50) };
        Assert.Empty((await discovery.ResolveProfileAsync(page, CancellationToken.None)).SupportedSelections);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);
        Assert.False(first.IsCompleted || second.IsCompleted);
        release.TrySetResult();
        Assert.All(await Task.WhenAll(first, second, discovery.ResolveProfileAsync(page with { }, CancellationToken.None)),
            profile => Assert.Equal(["off", "on"], profile.SupportedSelections));
        Assert.Equal(1, Volatile.Read(ref metadataRequests));
    }

    [Fact]
    public async Task ARunDoesNotWaitLongerForAProviderWhoseLastAnswerIsKnown()
    {
        var time = new Clock();
        var hangs = false;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            if (hangs) await Task.Delay(Timeout.Infinite, token);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            return Response(Envelope(body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                && kwargs.GetProperty("enable_thinking").GetBoolean() ? 1 : 0));
        }), timeProvider: time);
        var provider = Provider(ProviderTypes.TensorFold) with { RequestTimeout = TimeSpan.FromMinutes(5) };
        Assert.Equal(["off", "on"], (await discovery.ResolveProfileAsync(provider, CancellationToken.None, forRun: true)).SupportedSelections);
        hangs = true;
        time.Elapsed += TimeSpan.FromMinutes(11);
        Assert.Equal(["off", "on"], (await discovery.ResolveProfileAsync(provider with { }, CancellationToken.None, forRun: true)
            .WaitAsync(TimeSpan.FromSeconds(30))).SupportedSelections);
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
    public async Task SaturatedCacheNeverGrantsConfiguredControlWithoutDiscovery()
    {
        const int capacity = 256;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadataRequests = 0;
        var discovery = new ThinkingControlDiscovery(new AsyncFactory(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs))
                return Response(Envelope(kwargs.GetProperty("enable_thinking").GetBoolean() ? 1 : 0));
            if (!body.RootElement.TryGetProperty("return_tokens", out _)) return Response(Envelope(0));
            if (Interlocked.Increment(ref metadataRequests) == capacity) entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Response(request.RequestUri!.Host == "overflow" ? Envelope(0, control: false) : Envelope(0));
        }));
        var residents = Enumerable.Range(0, capacity).Select(_ => Provider(ProviderTypes.TensorFold)).ToArray();
        var pending = residents.Select(provider => discovery.ResolveAsync(provider, CancellationToken.None)).ToArray();
        var overflow = Provider(ProviderTypes.TensorFold) with
        {
            BaseUrl = new Uri("http://overflow/"),
            ConfigurationJson = """{"thinkingKeyword":"thinking","thinkingOnValue":"true","thinkingOffValue":"false"}"""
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
            Assert.Equal("thinking", (await discovery.ResolveAsync(overflow, CancellationToken.None)).Keyword);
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
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return !body.RootElement.TryGetProperty("chat_template_kwargs", out _) == metadata ? oversized : Envelope(1);
        }));
        Assert.Empty(await discovery.ResolveReasoningEffortsAsync(Provider(ProviderTypes.TensorFold), CancellationToken.None));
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

    // Earlier spellings a launcher accepts for Qwen3.8 Flash-Next's canonical tiers.
    private static readonly Dictionary<string, string> FlashNextAliases = new()
    { ["minimal"] = "low", ["high"] = "xhigh", ["max"] = "xhigh" };
    private static string Envelope(int token, string[]? efforts = null, bool control = true,
        Dictionary<string, string>? aliases = null) =>
        JsonSerializer.Serialize(new
        {
            tokens = new[] { token },
            count = 1,
            model = "model",
            context_length = 8192,
            harness_tokenizer_version = 1,
            capabilities = new
            {
                thinking_control = control ? new { keyword = "enable_thinking", on_value = true, off_value = false, top_level = false } : null,
                reasoning_efforts = efforts,
                reasoning_effort_aliases = aliases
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
