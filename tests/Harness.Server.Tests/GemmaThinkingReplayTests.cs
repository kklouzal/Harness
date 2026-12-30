using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GemmaThinkingReplayTests
{
    private static ProviderThinkingProfile Declared(string capabilities)
    {
        using var metadata = JsonDocument.Parse(
            $$"""{"count":17,"model":"selected-model","context_length":131072,"harness_tokenizer_version":1,"capabilities":{{capabilities}}}""");
        return ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, metadata.RootElement);
    }

    [Fact]
    public void DeclaredFactsGiveThinkingControlAndCurrentTurnReplay()
    {
        var profile = Declared("""{"structured_output":true,"vision":true,"video":true,"reasoning_efforts":[],"thinking_control":{"keyword":"enable_thinking","on_value":true,"off_value":false,"top_level":false},"preserve_reasoning":false,"reasoning_replay_field":"reasoning_content"}""");

        Assert.Equal(["off", "on"], profile.SupportedSelections);
        Assert.Equal("enable_thinking", profile.Toggle.Keyword);
        Assert.Same(profile.Toggle, profile.Toggle.ForRequest(true));
        Assert.Same(profile.Toggle, profile.Toggle.ForRequest(false));
        Assert.Equal(ProviderReasoningReplayPolicy.CurrentUserTurn, profile.ReplayPolicy);
        Assert.Equal("reasoning_content", profile.ReasoningReplayField);

        // Requests then carry only the template switch, and only a positive budget.
        using var off = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest("selected-model",
            [HarnessMessage.User("x")], 32, enableThinking: false, thinkingControl: profile.Toggle, thinkingTokenBudget: 0,
            thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: profile, providerType: ProviderTypes.TensorFold));
        Assert.False(off.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.False(off.RootElement.TryGetProperty("thinking_budget", out _));
    }

    [Fact]
    public void WithoutDeclaredFactsExplicitThinkingIsRefused()
    {
        // What the server reports until the launcher declares them: chat still works, explicit control doesn't.
        var profile = Declared("""{"structured_output":true,"vision":true,"video":true,"reasoning_efforts":[]}""");

        Assert.Empty(profile.SupportedSelections);
        Assert.Equal(ProviderReasoningReplayPolicy.Unknown, profile.ReplayPolicy);
        Assert.Same(profile.Toggle, profile.Toggle.ForRequest(null));
        Assert.Throws<ProviderUnavailableException>(() => profile.Toggle.ForRequest(false));
    }

    [Fact]
    public void DeclaredCurrentTurnReplayOnlyRestoresCurrentTurnThought()
    {
        var messages = ToolContinuationMessages();
        var profile = ProviderThinkingFixtures.TensorFold(ProviderThinkingFixtures.GemmaCapabilities);
        JsonObject Serialize(ProviderThinkingProfile selected) => JsonNode.Parse(
            OpenAiCompatibleRequestBuilder.SerializeChatRequest("selected-model", messages,
                true, 64, tools: [TextToSpeechTool.ToolDefinition], thinkingTokenBudget: -1,
                thinkingTokenBudgetFieldName: "thinking_budget", thinkingProfile: selected,
                providerType: ProviderTypes.TensorFold))!.AsObject();
        // Metadata without replay facts leaves the policy Unknown: no reasoning is replayed.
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
    [InlineData(null, -1, null, null)]
    [InlineData("on", -1, null, true)]
    [InlineData("on", 32, 32, true)]
    [InlineData("off", 0, null, false)]
    public async Task ActualCountAndGenerationPathsPreserveToolThoughtsAndSelectedBudget(
        string? selection, int budget, int? nativeBudget, bool? enabled)
    {
        var factory = new TensorFoldTestHttpClientFactory(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (request.RequestUri!.AbsolutePath == "/prefix/v1/tokenize")
            {
                var isOff = body.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                    && kwargs.TryGetProperty("enable_thinking", out var flag) && !flag.GetBoolean();
                return TensorFoldTestHttpClientFactory.Json(Metadata(isOff ? 2 : 1));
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
            // Not the discovery's own render, which asks for the text.
            return body.RootElement.GetProperty("messages").GetArrayLength() == messages.Length && !body.RootElement.TryGetProperty("return_prompt", out _);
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
            Assert.Equal(nativeBudget, payload.TryGetProperty("thinking_budget", out var sent) ? sent.GetInt32() : null);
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

    // The launcher's Gemma 4 metadata; the chat template it reports is irrelevant to Harness.
    private static string Metadata(int token) =>
        $$"""{"harness_tokenizer_version":1,"model":"selected-model","context_length":8192,"count":17,"tokens":[{{token}}],"chat_template_sha256":"{{new string('0', 64)}}","capabilities":{{ProviderThinkingFixtures.GemmaCapabilities}}}""";
}
