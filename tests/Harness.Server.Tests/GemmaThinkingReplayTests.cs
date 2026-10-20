using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GemmaThinkingReplayTests
{
    private const string Fingerprint = "ae53464bf3be25802b3a5b37def7fd89667067d7577049b3b2d74c4d8de4c6d4";
    private const string Revision = "4d7ae4984b7db7de8f8457170b3f1a419ee76d52";

    [Fact]
    public async Task ExactCurrentGoogleTemplateQualifiesCurrentUserThoughtReplay()
    {
        var template = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "gemma4-google-4d7ae498.jinja"), TestContext.Current.CancellationToken);
        Assert.Equal(Fingerprint, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(template))));
        var profile = ProviderThinkingProfiles.FromTemplate(template);
        Assert.Equal(Fingerprint, profile.TemplateSha256);
        Assert.Contains($"/google/gemma-4-26B-A4B-it/resolve/{Revision}/chat_template.jinja", profile.SourceUri);
        Assert.Equal("reasoning_content", profile.ReasoningReplayField);
        Assert.Equal(ProviderReasoningReplayPolicy.CurrentUserTurn, profile.ReplayPolicy);
        Assert.True(profile.SupportsReasoningWithTools);
        Assert.Equal(["off", "on"], profile.ToolChatSelections);
        Assert.Equal("enable_thinking", profile.Toggle.Keyword);
        Assert.True(profile.Select("on").OnValue!.Value.GetBoolean());
        Assert.False(profile.Select("off").OnValue!.Value.GetBoolean());
        Assert.Throws<ProviderUnavailableException>(() => profile.Select("high"));
        // A familiar model name or a changed template does not inherit this contract.
        var unknown = ProviderThinkingProfiles.FromTemplate(template + "\n");
        Assert.Null(unknown.ReasoningReplayField);
        Assert.Equal(ProviderReasoningReplayPolicy.Unknown, unknown.ReplayPolicy);
        using var metadata = JsonDocument.Parse(Metadata(new string('f', 64), 1, "gemma4-26b"));
        var namedUnknown = ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, metadata.RootElement);
        Assert.Null(namedUnknown.ReasoningReplayField);
        Assert.Empty(namedUnknown.SupportedSelections);
    }

    [Fact]
    public void NativeMetadataNeedNotRepeatQualifiedTemplateReplayFacts()
    {
        using var metadata = JsonDocument.Parse(Metadata(Fingerprint, 1));
        Assert.False(metadata.RootElement.GetProperty("capabilities").TryGetProperty("reasoning_replay_field", out _));
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, metadata.RootElement);
        Assert.Equal("reasoning_content", profile.ReasoningReplayField);
        Assert.Equal(ProviderReasoningReplayPolicy.CurrentUserTurn, profile.ReplayPolicy);
        Assert.Equal(["off", "on"], profile.SupportedSelections);
        Assert.True(profile.SupportsReasoningWithTools);
    }

    [Fact]
    public void QualifyingTheSameToolContinuationOnlyRestoresCurrentTurnThought()
    {
        var messages = ToolContinuationMessages();
        var profile = ProviderThinkingProfiles.FromTemplateFingerprint(Fingerprint);
        JsonObject Serialize(ProviderThinkingProfile selected) => JsonNode.Parse(
            OpenAiCompatibleRequestBuilder.SerializeChatRequest("selected-model", messages,
                true, 64, tools: [TextToSpeechTool.ToolDefinition], thinkingTokenBudget: -1,
                thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: selected,
                providerType: ProviderTypes.TensorFold))!.AsObject();
        // The pre-registration ae534/metadata-without-replay-facts result was Unknown.
        var before = Serialize(ProviderThinkingProfile.Unknown);
        var after = Serialize(profile);
        Assert.Null(before["messages"]![4]!["reasoning_content"]);
        Assert.Equal("Retain this thought across the tool result",
            after["messages"]![4]!["reasoning_content"]!.GetValue<string>());
        Assert.Null(after["messages"]![1]!["reasoning_content"]);
        Assert.True(after["messages"]![4]!.AsObject().Remove("reasoning_content"));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData(null, -1, 0, null)]
    [InlineData("on", -1, 0, true)]
    [InlineData("on", 32, 32, true)]
    [InlineData("off", 0, 0, false)]
    public async Task ActualCountAndGenerationPathsPreserveToolThoughtsAndSelectedBudget(
        string? selection, int budget, int nativeBudget, bool? enabled)
    {
        var factory = new TensorFoldTestHttpClientFactory(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (request.RequestUri!.AbsolutePath == "/prefix/v1/tokenize")
            {
                var isOff = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                    && kwargs.TryGetProperty("enable_thinking", out var flag) && !flag.GetBoolean();
                return TensorFoldTestHttpClientFactory.Json(Metadata(Fingerprint, isOff ? 2 : 1));
            }
            Assert.Equal("/prefix/v1/chat/completions", request.RequestUri.AbsolutePath);
            return TensorFoldTestHttpClientFactory.Sse(
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"Current reasoning\"},\"finish_reason\":null}]}\n\n"
                + "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Done\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":17,\"completion_tokens\":2,\"total_tokens\":19}}\n\n"
                + "data: [DONE]\n\n");
        });
        var discovery = new ThinkingControlDiscovery(factory);
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, discovery);
        var provider = TensorFoldContextServiceTests.Provider();
        var messages = ToolContinuationMessages();
        HarnessToolDefinition[] tools = [TextToSpeechTool.ToolDefinition];
        var options = new HarnessPromptMeasurementOptions(selection, budget);
        Assert.Equal(17, await adapter.CountPromptTokensAsync(provider, messages,
            HarnessToolChoice.Auto, tools, options, TestContext.Current.CancellationToken));
        var result = await adapter.CompleteChatAsync(provider,
            new(messages, provider.Model, Tools: tools, MaxCompletionTokens: 64,
                ReasoningEffort: selection, ThinkingTokenBudget: budget), TestContext.Current.CancellationToken);
        Assert.Equal("Done", result.AssistantContent);
        Assert.Equal("Current reasoning", result.ReasoningContent);

        var requests = factory.Requests.Where(request =>
        {
            using var body = JsonDocument.Parse(request.Body!);
            return body.RootElement.GetProperty("messages").GetArrayLength() == messages.Length;
        }).ToArray();
        Assert.Equal(2, requests.Length);
        using var counted = JsonDocument.Parse(requests.Single(request => request.Path.EndsWith("/tokenize", StringComparison.Ordinal)).Body!);
        using var generated = JsonDocument.Parse(requests.Single(request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal)).Body!);
        Assert.True(JsonElement.DeepEquals(counted.RootElement.GetProperty("messages"), generated.RootElement.GetProperty("messages")));
        foreach (var payload in new[] { counted.RootElement, generated.RootElement })
        {
            var wire = payload.GetProperty("messages");
            Assert.False(wire[1].TryGetProperty("reasoning_content", out _));
            Assert.Equal("Retain this thought across the tool result", wire[4].GetProperty("reasoning_content").GetString());
            Assert.Equal(JsonValueKind.Null, wire[4].GetProperty("content").ValueKind);
            Assert.Equal("current_call", wire[4].GetProperty("tool_calls")[0].GetProperty("id").GetString());
            Assert.Equal("tool", wire[5].GetProperty("role").GetString());
            Assert.Equal("current_call", wire[5].GetProperty("tool_call_id").GetString());
            Assert.Equal("{\"status\":\"attached\"}", wire[5].GetProperty("content").GetString());
            Assert.Equal(nativeBudget, payload.GetProperty("thinking_budget").GetInt32());
            if (enabled is bool flag)
                Assert.Equal(flag, payload.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            else Assert.False(payload.TryGetProperty("chat_template_kwargs", out _));
            Assert.False(payload.TryGetProperty("ignore_eos", out _));
            Assert.False(payload.TryGetProperty("stop", out _));
        }
    }

    private static HarnessMessage[] ToolContinuationMessages() =>
    [
        HarnessMessage.User("Earlier task"),
        HarnessMessage.Assistant(null, [new("old_call", "tts", "{\"text\":\"Earlier reply\"}")], "Earlier private thought"),
        HarnessMessage.ToolResult("old_call", "{\"status\":\"attached\"}"),
        HarnessMessage.User("Current task"),
        HarnessMessage.Assistant(null, [new("current_call", "tts", "{\"text\":\"Current reply\"}")], "Retain this thought across the tool result"),
        HarnessMessage.ToolResult("current_call", "{\"status\":\"attached\"}")
    ];

    private static string Metadata(string fingerprint, int token, string model = "selected-model") => JsonSerializer.Serialize(new
    {
        harness_tokenizer_version = 1,
        model,
        context_length = 8192,
        count = 17,
        tokens = new[] { token },
        chat_template_sha256 = fingerprint,
        capabilities = new { structured_output = true, vision = true, video = true, reasoning_efforts = Array.Empty<string>() }
    });
}
