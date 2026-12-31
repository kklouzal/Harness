using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakToolsTests
{
    private const string Binding = "11111111-1111-4111-8111-111111111111";
    private static string Capture(string mode, string extra = "") =>
        "{\"binding_id\":\"" + Binding + "\",\"user_id\":\"person\",\"publication_id\":\"source\",\"mode\":\"" + mode + "\"" + extra + "}";

    [Theory]
    [InlineData("image", null)]
    [InlineData("video", 5)]
    [InlineData("audio", 5)]
    public void CaptureParsesModesAndTheirActualDurationContract(string mode, int? duration)
    {
        Assert.True(CloakTools.TryParseArguments(CloakTools.CaptureName, Capture(mode), out var parsed, out var error), error);
        Assert.Equal(Guid.Parse(Binding), parsed!.BindingId);
        Assert.Equal(mode, parsed.Mode);
        Assert.Equal(duration, parsed.DurationSeconds);
        Assert.Equal(mode == "video" ? true : (bool?)null, parsed.IncludeAudio);
    }

    [Theory]
    [InlineData("image", ",\"duration_seconds\":1")]
    [InlineData("audio", ",\"duration_seconds\":0")]
    [InlineData("video", ",\"duration_seconds\":31")]
    [InlineData("video", ",\"duration_seconds\":1.5")]
    [InlineData("video", ",\"duration_seconds\":\"5\"")]
    [InlineData("image", ",\"audio_publication_id\":\"mic\"")]
    [InlineData("audio", ",\"audio_publication_id\":\"mic\"")]
    [InlineData("image", ",\"include_audio\":true")]
    [InlineData("audio", ",\"include_audio\":false")]
    [InlineData("video", ",\"include_audio\":\"false\"")]
    [InlineData("video", ",\"include_audio\":false,\"audio_publication_id\":\"mic\"")]
    [InlineData("invalid", "")]
    [InlineData("video", ",\"unexpected\":true")]
    public void CaptureRejectsInvalidModesDurationsAndCrossModeParameters(string mode, string extra)
    {
        Assert.False(CloakTools.TryParseArguments(CloakTools.CaptureName, Capture(mode, extra), out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void VideoAudioDefaultCanBeExplicitlyDisabledOrOverridden()
    {
        Assert.True(CloakTools.TryParseArguments(CloakTools.CaptureName,
            Capture("video", ",\"include_audio\":false"), out var videoOnly, out _));
        Assert.False(videoOnly!.IncludeAudio);
        Assert.True(CloakTools.TryParseArguments(CloakTools.CaptureName,
            Capture("video", ",\"audio_publication_id\":\"stream-audio\""), out var withAudio, out _));
        Assert.True(withAudio!.IncludeAudio);
        Assert.Equal("stream-audio", withAudio.AudioPublicationId);
    }

    [Fact]
    public void DiscoveryAndUserLookupKeepSeparateArgumentContracts()
    {
        Assert.True(CloakTools.TryParseArguments(CloakTools.StreamsName, "{}", out _, out _));
        Assert.False(CloakTools.TryParseArguments(CloakTools.StreamsName, "{\"user_id\":\"person\"}", out _, out _));
        Assert.True(CloakTools.TryParseArguments(CloakTools.UserName,
            "{\"query\":\" @Alice \"}", out var user, out _));
        Assert.Equal("@Alice", user!.Query);
        Assert.Null(user.BindingId);
        Assert.True(CloakTools.TryParseArguments(CloakTools.UserName,
            "{\"query\":\"Alice\",\"binding_id\":\"" + Binding + "\"}", out user, out _));
        Assert.Equal(Guid.Parse(Binding), user!.BindingId);
        Assert.False(CloakTools.TryParseArguments(CloakTools.UserName, "{}", out _, out _));
        Assert.False(CloakTools.TryParseArguments(CloakTools.UserName, "{\"query\":\" \"}", out _, out _));
        Assert.False(CloakTools.TryParseArguments(CloakTools.UserName,
            JsonSerializer.Serialize(new { query = new string('x', 257) }), out _, out _));
    }

    [Fact]
    public void CaptureBoundsIdentifiersAndRequiresRealUuid()
    {
        foreach (var property in new[] { "user_id", "publication_id", "audio_publication_id" })
        {
            var arguments = new Dictionary<string, object>
            {
                ["binding_id"] = Binding,
                ["user_id"] = "person",
                ["publication_id"] = "screen",
                ["mode"] = "video",
                [property] = new string('x', 257)
            };
            Assert.False(CloakTools.TryParseArguments(CloakTools.CaptureName, JsonSerializer.Serialize(arguments), out _, out _));
        }
        Assert.False(CloakTools.TryParseArguments(CloakTools.CaptureName,
            Capture("image").Replace(Binding, Guid.Empty.ToString()), out _, out _));
        Assert.False(CloakTools.TryParseArguments(CloakTools.CaptureName,
            Capture("image").Replace(Binding, "not-a-uuid"), out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConditionalCatalogPreservesExistingRolesAndRejectsAbsentToolCalls(bool child)
    {
        var unbound = HarnessToolCatalog.ForConversation(child, false, false);
        var bound = HarnessToolCatalog.ForConversation(child, true, false);
        Assert.Same(child ? HarnessToolCatalog.ChildTools : HarnessToolCatalog.All, unbound);
        Assert.Equal(unbound.Count + 3, bound.Count);
        Assert.Equal(unbound, bound.Take(unbound.Count));
        foreach (var definition in CloakTools.Definitions)
        {
            Assert.DoesNotContain(unbound, tool => tool.Name == definition.Name);
            Assert.Contains(bound, tool => ReferenceEquals(tool, definition));
            var json = definition.Name == CloakTools.CaptureName ? Capture("image")
                : definition.Name == CloakTools.UserName ? "{\"query\":\"Alice\"}" : "{}";
            var accepted = RunWorker.AdmitToolCall(new("call", definition.Name, json), "test", bound);
            Assert.Null(accepted.Error);
            var rejected = RunWorker.AdmitToolCall(new("call", definition.Name, json), "test", unbound);
            Assert.Contains("not currently bound", rejected.Error);
        }
        const string written = "<tool_call>{\"name\":\"cloak_streams\",\"arguments\":{}}</tool_call>";
        var unavailable = TextualToolCall.Detect(written, unbound)!;
        Assert.Equal((0, "cloak_streams"), (unavailable.ToolNames.Count, unavailable.UnknownTool));
        Assert.Contains("not currently bound", TextualToolCall.Correction(unavailable, unbound), StringComparison.Ordinal);
        Assert.Equal(["cloak_streams"], TextualToolCall.Detect(written, bound)!.ToolNames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MusicIsAdvertisedOnlyForABoundVoiceChannel(bool child)
    {
        var bound = HarnessToolCatalog.ForConversation(child, true, false);
        var voice = HarnessToolCatalog.ForConversation(child, true, false, cloakVoice: true);
        Assert.Same(HarnessToolCatalog.ForConversation(child, false, false),
            HarnessToolCatalog.ForConversation(child, false, false, cloakVoice: true));
        Assert.Equal(bound.Append(CloakTools.MusicDefinition), voice);
        Assert.Contains(HarnessToolCatalog.KnownTools, tool => ReferenceEquals(tool, CloakTools.MusicDefinition));
        const string call = """{"action":"pause"}""";
        Assert.Null(RunWorker.AdmitToolCall(new("call", CloakTools.MusicName, call), "test", voice).Error);
        Assert.NotNull(RunWorker.AdmitToolCall(new("call", CloakTools.MusicName, call), "test", bound).Error);
        // The description says when to call it and how "stop" is meant.
        var description = CloakTools.MusicDefinition.Description;
        foreach (var phrase in new[] { "play some music", "stop the music", "a plain \"stop\" is pause", "when:", "change", "status",
                     "find me something by", "call search", "Prefer actual music", "confident match",
                     "playlist for a youtube_playlist candidate" })
            Assert.Contains(phrase, description);
    }

    [Theory]
    [InlineData("""{"action":"play","query":"bohemian rhapsody"}""", "play", "bohemian rhapsody", null, null, null, null, null)]
    [InlineData("""{"action":"play","url":"https://youtu.be/dQw4w9WgXcQ","when":"now"}""", "play", null, "https://youtu.be/dQw4w9WgXcQ", "now", null, null, null)]
    [InlineData("""{"action":"playlist","query":"lofi hip hop","when":"next"}""", "playlist", "lofi hip hop", null, "next", null, null, null)]
    [InlineData("""{"action":"volume","level":10}""", "volume", null, null, null, 10, null, null)]
    [InlineData("""{"action":"volume","change":-2}""", "volume", null, null, null, null, -2, null)]
    [InlineData("""{"action":"remove","number":3}""", "remove", null, null, null, null, null, 3)]
    [InlineData("""{"action":"status"}""", "status", null, null, null, null, null, null)]
    [InlineData("""{"action":"skip"}""", "skip", null, null, null, null, null, null)]
    [InlineData("""{"action":"search","query":"chill jazz"}""", "search", "chill jazz", null, null, null, null, null)]
    public void MusicArgumentsParseByAction(string json, string action, string? query, string? url, string? when,
        int? level, int? change, int? number)
    {
        Assert.True(CloakTools.TryParseArguments(CloakTools.MusicName, json, out var arguments, out var error), error);
        Assert.Equal((action, query, url, when, level, change, number),
            (arguments!.MusicAction, arguments.Query, arguments.Url, arguments.When, arguments.Level, arguments.Change, arguments.Number));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"action":"stop"}""")]
    [InlineData("""{"action":"play"}""")]
    [InlineData("""{"action":"play","query":"a","url":"https://youtu.be/dQw4w9WgXcQ"}""")]
    [InlineData("""{"action":"play","query":""}""")]
    [InlineData("""{"action":"play","query":"a","when":"later"}""")]
    [InlineData("""{"action":"play","query":"a","level":3}""")]
    [InlineData("""{"action":"pause","query":"a"}""")]
    [InlineData("""{"action":"volume"}""")]
    [InlineData("""{"action":"volume","level":5,"change":1}""")]
    [InlineData("""{"action":"volume","level":11}""")]
    [InlineData("""{"action":"volume","change":10}""")]
    [InlineData("""{"action":"volume","level":"5"}""")]
    [InlineData("""{"action":"remove"}""")]
    [InlineData("""{"action":"remove","number":1}""")]
    [InlineData("""{"action":"status","extra":true}""")]
    [InlineData("""{"action":"search"}""")]
    [InlineData("""{"action":"search","query":"a","kind":"album"}""")]
    [InlineData("""{"action":"search","url":"https://youtu.be/dQw4w9WgXcQ"}""")]
    [InlineData("""{"action":"play","query":"a","kind":"song"}""")]
    public void MusicArgumentsRejectWhatTheActionDoesNotTake(string json) =>
        Assert.False(CloakTools.TryParseArguments(CloakTools.MusicName, json, out _, out _));

    [Fact]
    public void MusicRequesterIsBoundedWithoutSplittingACharacter()
    {
        Assert.Null(CloakToolService.CleanRequester(" \t\u0000 "));
        Assert.Equal("Ann  Lee", CloakToolService.CleanRequester(" Ann\n\u0000Lee "));
        Assert.Equal(new string('a', 64), CloakToolService.CleanRequester(new string('a', 80)));
        // A pair straddling the 64-unit cut is dropped whole, never left as a lone high surrogate.
        var straddling = CloakToolService.CleanRequester(new string('a', 63) + "\U0001F3B5" + "tail")!;
        Assert.Equal(new string('a', 63), straddling);
        Assert.True(straddling.EnumerateRunes().All(rune => rune.Value != 0xFFFD));
        Assert.Equal(new string('a', 62) + "\U0001F3B5", CloakToolService.CleanRequester(new string('a', 62) + "\U0001F3B5" + "tail"));
    }

    [Fact]
    public void MusicSearchKindIsParsed()
    {
        Assert.True(CloakTools.TryParseArguments(CloakTools.MusicName, """{"action":"search","query":"lofi","kind":"playlist"}""",
            out var arguments, out var error), error);
        Assert.Equal(("search", "lofi", "playlist"), (arguments!.MusicAction, arguments.Query, arguments.Kind));
    }

    [Fact]
    public async Task AServiceWithoutAScopeQueryIsBoundButNotVoice()
    {
        var service = new RecordingCloakTools { BoundConversation = Guid.NewGuid() };
        ICloakToolService tools = service;
        Assert.Equal(CloakToolScope.Bound, await tools.ReadScopeAsync(Guid.NewGuid(), service.BoundConversation!.Value,
            TestContext.Current.CancellationToken));
        Assert.Equal(CloakToolScope.None, await tools.ReadScopeAsync(Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BindingSnapshotUsesActualConversationAndRefreshesAtBoundary()
    {
        var owner = Guid.NewGuid();
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        var service = new RecordingCloakTools { BoundConversation = parent };
        var parentCatalog = new ConversationToolCatalog(false, service, owner, parent);
        var childCatalog = new ConversationToolCatalog(true, service, owner, child);
        Assert.True(await parentCatalog.RefreshAsync(TestContext.Current.CancellationToken));
        Assert.False(await childCatalog.RefreshAsync(TestContext.Current.CancellationToken));
        Assert.Contains(parentCatalog.Tools, tool => tool.Name == CloakTools.CaptureName);
        Assert.DoesNotContain(childCatalog.Tools, tool => CloakTools.IsKnown(tool.Name));
        service.BoundConversation = child;
        Assert.True(await parentCatalog.RefreshAsync(TestContext.Current.CancellationToken));
        Assert.True(await childCatalog.RefreshAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain(parentCatalog.Tools, tool => CloakTools.IsKnown(tool.Name));
        Assert.Contains(childCatalog.Tools, tool => tool.Name == CloakTools.UserName);
        Assert.Equal(new[] { (owner, parent), (owner, child), (owner, parent), (owner, child) }, service.BindingChecks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundHttpGenerationAndBothCountersCarryIdenticalDefinitions(bool child)
    {
        var tools = HarnessToolCatalog.ForConversation(child, true, false);
        HarnessMessage[] messages = [HarnessMessage.User("Inspect Alice's screen.")];
        using var chat = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, false, 100, tools: tools));
        using var llama = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages, tools: tools));
        using var vllm = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("model", messages, "auto", tools));
        var definitions = chat.RootElement.GetProperty("tools");
        Assert.Equal(tools.Count, definitions.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(definitions, llama.RootElement.GetProperty("tools")));
        Assert.True(JsonElement.DeepEquals(definitions, vllm.RootElement.GetProperty("tools")));
        foreach (var tool in CloakTools.Definitions)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            foreach (var property in tool.InputSchema.GetProperty("properties").EnumerateObject())
                Assert.Equal(JsonValueKind.String, property.Value.GetProperty("type").ValueKind);
        }
    }

    [Fact]
    public async Task RuntimeProbeCacheSeparatesEffectiveCatalogs()
    {
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Test", ProviderTypes.TensorFold,
            null, "test", TimeSpan.FromSeconds(10), true, 0);
        var tools = HarnessToolCatalog.All;
        var probe = new RecordingRuntimeProbe();
        var bound = new ConversationRuntimeSystemMessage(probe, () => tools);
        var status = new RuntimeContextStatusService();
        Assert.True(await status.IsSupportedAsync(provider, bound, TestContext.Current.CancellationToken));
        tools = HarnessToolCatalog.ForConversation(false, true, false);
        Assert.True(await status.IsSupportedAsync(provider, bound, TestContext.Current.CancellationToken));
        tools = HarnessToolCatalog.All;
        Assert.True(await status.IsSupportedAsync(provider, bound, TestContext.Current.CancellationToken));
        Assert.Equal(2, probe.Catalogs.Count);
        Assert.Same(HarnessToolCatalog.All, probe.Catalogs[0]);
        Assert.Same(HarnessToolCatalog.ForConversation(false, true, false), probe.Catalogs[1]);
    }

    [Fact]
    public void NativeContinuationIdentityChangesWithBindingAndRole()
    {
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Test", ProviderTypes.Codex,
            null, "test", TimeSpan.FromSeconds(10), true, 0);
        var fingerprints = new HashSet<string>();
        foreach (var child in new[] { false, true })
            foreach (var bound in new[] { false, true })
                Assert.True(fingerprints.Add(HarnessToolCatalog.ContinuationFingerprint(provider,
                    "scope", "policy", HarnessToolCatalog.ForConversation(child, bound, false))));
    }

    private sealed class RecordingRuntimeProbe : IProviderRuntimeSystemMessageCapability
    {
        internal List<IReadOnlyList<HarnessToolDefinition>> Catalogs { get; } = [];
        public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Selected tools must be explicit.");
        public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, IReadOnlyList<HarnessToolDefinition> tools,
            CancellationToken cancellationToken)
        {
            Catalogs.Add(tools);
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingCloakTools : ICloakToolService
    {
        internal Guid? BoundConversation { get; set; }
        internal List<(Guid Owner, Guid Conversation)> BindingChecks { get; } = [];
        public Task<bool> IsBoundAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
        {
            BindingChecks.Add((ownerUserId, conversationId));
            return Task.FromResult(BoundConversation == conversationId);
        }
        public Task<HarnessToolResult> ExecuteAsync(RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId,
            string workspace, string toolName, CloakToolArguments arguments, bool supportsImages, bool supportsVideos, bool supportsAudio,
            CancellationToken cancellationToken) => throw new InvalidOperationException("This test does not execute capture.");
    }
}
