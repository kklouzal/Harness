using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SubagentToolsTests
{
    [Fact]
    public void ChildRunChangesNotifyOnlyTheParentConversationStream()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        using var parentStream = broadcaster.Subscribe(owner, parent)!;
        using var otherOwnerStream = broadcaster.Subscribe(Guid.NewGuid(), parent)!;
        var claim = new RunWorker.RunClaim(Guid.NewGuid(), owner, child, Guid.NewGuid(), "Provider", "fixture", null, "model",
            null, TimeSpan.FromSeconds(60));
        Assert.False(claim.IsSubagent);
        RunWorker.NotifySubagentParent(broadcaster, claim);
        Assert.False(parentStream.DurableStateChanges.TryRead(out _));

        var childClaim = claim with { ParentConversationId = parent };
        Assert.True(childClaim.IsSubagent);
        RunWorker.NotifySubagentParent(broadcaster, childClaim);
        Assert.True(parentStream.DurableStateChanges.TryRead(out _));
        Assert.False(otherOwnerStream.DurableStateChanges.TryRead(out _));
        RunWorker.NotifySubagentParent(null, childClaim);
    }

    [Fact]
    public void DefinitionsMatchTheBoundedLifecycle()
    {
        Assert.Equal(new[] { "subagent_create", "subagent_status", "subagent_cancel", "subagent_wait" },
            SubagentTools.ToolDefinitions.Select(tool => tool.Name));
        Assert.All(SubagentTools.ToolDefinitions, tool => Assert.True(SubagentTools.IsKnown(tool.Name)));
        Assert.False(SubagentTools.IsKnown("subagent_spawn"));
        Assert.Contains("8000", SubagentTools.SystemPrompt);
        Assert.Contains("cannot delegate", SubagentTools.SystemPrompt);
    }

    [Fact]
    public void CreateTrimsInputsAndDoesNotRequireParentHistory()
    {
        Assert.True(SubagentTools.TryParseArguments(SubagentTools.CreateName,
            "{\"title\":\"  Tests  \",\"prompt\":\" Verify cancellation. \\n\"}", out var args, out var error), error);
        Assert.Equal("Tests", args!.Title);
        Assert.Equal("Verify cancellation.", args.Prompt);
        Assert.Null(args.SubagentId);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("\"text\"")]
    [InlineData("")]
    [InlineData("{]")]
    [InlineData("{/* comment */}")]
    [InlineData("{\"title\":\"x\",}")]
    [InlineData("{\"\\uD800\":\"x\"}")]
    public void AllToolsRejectMalformedOrNonObjectArguments(string json)
    {
        foreach (var tool in SubagentTools.ToolDefinitions)
            Reject(tool.Name, json);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"title\":\"x\"}")]
    [InlineData("{\"title\":null,\"prompt\":\"x\"}")]
    [InlineData("{\"title\":1,\"prompt\":\"x\"}")]
    [InlineData("{\"title\":\"x\",\"prompt\":false}")]
    [InlineData("{\"title\":\"x\",\"prompt\":[]}")]
    [InlineData("{\"title\":\"x\",\"prompt\":{}}")]
    [InlineData("{\"title\":\" \",\"prompt\":\"x\"}")]
    [InlineData("{\"title\":\"x\",\"prompt\":\"\\t\\n\"}")]
    [InlineData("{\"title\":\"x\",\"prompt\":\"\\uD800\"}")]
    [InlineData("{\"title\":\"x\",\"prompt\":\"x\",\"Title\":\"x\"}")]
    [InlineData("{\"title\":\"x\",\"prompt\":\"x\",\"title\":\"y\"}")]
    [InlineData("{\"title\":\"x\",\"prompt\":\"x\",\"pr\\u006fmpt\":\"y\"}")]
    public void CreateRejectsInvalidAndDuplicateProperties(string json) => Reject(SubagentTools.CreateName, json);

    [Theory]
    [InlineData("title", 100)]
    [InlineData("prompt", 16000)]
    public void TextLimitsUseDecodedUnicodeScalarsAfterTrimming(string property, int limit)
    {
        var fields = new Dictionary<string, string> { ["title"] = "t", ["prompt"] = "p" };
        var text = string.Concat(Enumerable.Repeat("😀", limit));
        fields[property] = " " + text + " ";
        Assert.True(SubagentTools.TryParseArguments(SubagentTools.CreateName,
            JsonSerializer.Serialize(fields), out var args, out var error), error);
        Assert.Equal(text, property == "title" ? args!.Title : args!.Prompt);
        fields[property] = text + "x";
        Reject(SubagentTools.CreateName, JsonSerializer.Serialize(fields));
    }

    [Fact]
    public void DescriptionAliasTargetsOnlyTheCreateTitle()
    {
        var alias = Assert.Single(SubagentTools.ArgumentAliases);
        Assert.Equal(("description", "title"), (alias.Key, alias.Value));
        var declaring = SubagentTools.ToolDefinitions.Where(tool =>
            tool.InputSchema.GetProperty("properties").TryGetProperty(alias.Value, out _)).ToArray();
        Assert.Equal(SubagentTools.CreateName, Assert.Single(declaring).Name);
        Assert.All(SubagentTools.ToolDefinitions, tool =>
            Assert.False(tool.InputSchema.GetProperty("properties").TryGetProperty(alias.Key, out _)));
    }

    [Fact]
    public void StatusCanListOrSelectAndCancelRequiresIdentity()
    {
        var id = Guid.NewGuid();
        Assert.True(SubagentTools.TryParseArguments(SubagentTools.StatusName, "{}", out var list, out var error), error);
        Assert.Null(list!.SubagentId);
        foreach (var name in new[] { SubagentTools.StatusName, SubagentTools.CancelName })
        {
            Assert.True(SubagentTools.TryParseArguments(name, JsonSerializer.Serialize(new { subagent_id = id }), out var args, out error), error);
            Assert.Equal(id, args!.SubagentId);
        }
        Reject(SubagentTools.CancelName, "{}");
        Assert.True(SubagentTools.TryParseArguments(SubagentTools.WaitName, " {} ", out var wait, out error), error);
        Assert.Equal(new SubagentTools.Arguments(), wait);
        Reject(SubagentTools.WaitName, "{\"subagent_id\":null}");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    [InlineData("\"not-a-uuid\"")]
    [InlineData("\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("\"cfef891f91a84bff9dce28ce4d018d88\"")]
    [InlineData("\"\\uD800\"")]
    public void IdentityRejectsInvalidValues(string value)
    {
        foreach (var name in new[] { SubagentTools.StatusName, SubagentTools.CancelName })
            Reject(name, "{\"subagent_id\":" + value + "}");
    }

    [Fact]
    public void IdentityRejectsDuplicatesAndUnknownProperties()
    {
        var id = Guid.NewGuid().ToString();
        foreach (var name in new[] { SubagentTools.StatusName, SubagentTools.CancelName })
        {
            Reject(name, "{\"subagent_id\":\"" + id + "\",\"subagent_\\u0069d\":\"" + id + "\"}");
            Reject(name, "{\"parent_id\":\"" + id + "\"}");
        }
        Reject("subagent_unknown", "{}");
        Reject(SubagentTools.CreateName, new string(' ', 200_000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TokenizationSerializesTheSameEffectiveToolsAsChat(bool empty)
    {
        IReadOnlyList<HarnessToolDefinition> tools = empty ? [] : [SubagentTools.ToolDefinitions[1]];
        IReadOnlyList<HarnessMessage> messages = [];
        using var chat = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "test", messages, false, 100, tools: tools));
        using var llama = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages, tools: tools));
        using var vllm = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("test", messages, "auto", tools));
        if (empty)
        {
            foreach (var request in new[] { chat, llama, vllm })
            {
                Assert.False(request.RootElement.TryGetProperty("tools", out _));
                Assert.False(request.RootElement.TryGetProperty("tool_choice", out _));
            }
            return;
        }
        var expected = chat.RootElement.GetProperty("tools");
        Assert.Equal(1, expected.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(expected, llama.RootElement.GetProperty("tools")));
        Assert.True(JsonElement.DeepEquals(expected, vllm.RootElement.GetProperty("tools")));
    }

    private static void Reject(string name, string json)
    {
        Assert.False(SubagentTools.TryParseArguments(name, json, out var args, out var error));
        Assert.Null(args);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("title")]
    [InlineData("prompt")]
    public void CreateRejectsDecodedNul(string field)
    {
        var arguments = new Dictionary<string, string> { ["title"] = "Title", ["prompt"] = "Work" };
        arguments[field] = "before\0after";
        Reject(SubagentTools.CreateName, JsonSerializer.Serialize(arguments));
    }

    [Theory]
    [InlineData(null, "No final summary was produced.")]
    [InlineData(" \r\n", "No final summary was produced.")]
    [InlineData("  indented code\r\n\t ", "  indented code")]
    [InlineData("done😀\n", "done😀")]
    public void ForwardedReportHasTrimStableEndWithoutDestroyingIndentation(string? input, string expected)
    {
        Assert.Equal(expected, SubagentStore.ReportSummary(input));
    }

    [Fact]
    public void ForwardedReportRemainsBoundedAtSupplementaryUnicodeCut()
    {
        var value = new string('x', SubagentStore.MaximumSummaryCharacters - 101) + "😀" + new string('y', 300);
        var result = SubagentStore.ReportSummary(value);
        Assert.True(result.Length <= SubagentStore.MaximumSummaryCharacters);
        Assert.EndsWith("[Report truncated; full output remains in the child conversation.]", result);
        _ = new System.Text.UTF8Encoding(false, true).GetBytes(result);
    }

}
