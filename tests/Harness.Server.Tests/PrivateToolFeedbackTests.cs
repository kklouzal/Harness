using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PrivateToolFeedbackTests
{
    private static readonly HarnessFunctionDefinition Function = PersistentGoalLedgerContract.SubmissionFunction;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedCallsPreserveFullGroupAndNormalizeDuplicateProviderIds(bool multiple)
    {
        var calls = multiple ? new[] { Call("call_0", "wrong_tool", "{}"), Call("call_0", "submit_goal_delta", "{}") }
            : new[] { Call("call_0", "wrong_tool", "{}") };
        var error = Reject(calls);
        Assert.Equal(multiple ? "multiple_calls" : "unexpected_call", error.FailureCategory);
        Assert.Equal(calls.Length, error.ReceivedCalls.Count);
        Assert.DoesNotContain("wrong_tool", error.Message);
        var feedback = PrivateToolFeedback.Create(error.ReceivedCalls, "{\"error\":\"No operations applied.\"}", "attempt_1");
        HarnessTranscript.Validate(feedback);
        Assert.Equal(calls.Length + 1, feedback.Count);
        Assert.Equal(calls.Length, feedback[0].ToolCalls.Select(call => call.CallId).Distinct().Count());
        for (var index = 0; index < calls.Length; index++)
        {
            Assert.Equal(feedback[0].ToolCalls[index].CallId, feedback[index + 1].ToolCallId);
            using var result = JsonDocument.Parse(feedback[index + 1].Content!);
            Assert.Equal("No operations applied.", result.RootElement.GetProperty("error").GetString());
            Assert.Equal("call_0", result.RootElement.GetProperty("harnessReplay").GetProperty("receivedCallId").GetString());
        }
    }

    [Theory]
    [InlineData("{\"text\":")]
    [InlineData("[1,2]")]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"text\":\"\\uD800\"}")]
    [InlineData("{\"text\":\"\\u0000\"}")]
    [InlineData("{\"\\uD800\":1}")]
    public void InvalidArgumentDocumentsUseExplicitPlaceholderWithoutLosingReceivedText(string arguments)
    {
        var error = Reject([Call("id", "wrong_tool", arguments)]);
        var feedback = PrivateToolFeedback.Create(error.ReceivedCalls, "{\"error\":\"Rejected\"}", "attempt_1");
        Assert.Equal("{}", feedback[0].ToolCalls[0].ArgumentsJson);
        using var result = JsonDocument.Parse(feedback[1].Content!);
        var replay = result.RootElement.GetProperty("harnessReplay");
        Assert.True(replay.GetProperty("argumentsReplacedForReplay").GetBoolean());
        Assert.Equal(arguments, replay.GetProperty("receivedArguments").GetString());
        using var wire = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("Observe"), .. feedback], 100, function: Function));
        using var replayArguments = JsonDocument.Parse(wire.RootElement.GetProperty("messages")[1].GetProperty("tool_calls")[0]
            .GetProperty("function").GetProperty("arguments").GetString()!);
        Assert.Equal(JsonValueKind.Object, replayArguments.RootElement.ValueKind);
    }

    [Fact]
    public void ValidArgumentsRemainExactAndAppendedGroupsNeverReuseTranscriptIds()
    {
        const string arguments = "{ \"operations\" : [], \"decision\": \"apply\" }";
        IReadOnlyList<HarnessMessage> messages = [HarnessMessage.User("Observe")];
        var received = new[] { new HarnessToolCall("call_0", "submit_goal_delta", arguments) };
        messages = PrivateToolFeedback.Append(messages, received, "first error");
        messages = PrivateToolFeedback.Append(messages, received, "second error");
        HarnessTranscript.Validate(messages);
        var calls = messages.SelectMany(message => message.ToolCalls).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.NotEqual(calls[0].CallId, calls[1].CallId);
        Assert.All(calls, call => Assert.Equal(arguments, call.ArgumentsJson));
    }

    [Fact]
    public void MissingOrAmbiguousGroupNeverFabricatesOrPartiallyReplaysCalls()
    {
        var missing = Reject([]);
        Assert.Equal("missing_call", missing.FailureCategory);
        Assert.Empty(missing.ReceivedCalls);
        Assert.Empty(PrivateToolFeedback.Create(missing.ReceivedCalls, "No call received", "attempt_1"));
        var malformedSibling = new { id = "", type = "function", function = new { name = "submit_goal_delta", arguments = "{}" } };
        var error = Reject([Call("good", "submit_goal_delta", "{}"), malformedSibling]);
        Assert.Empty(error.ReceivedCalls);
    }

    [Fact]
    public void InvalidEnvelopeContentRetainsAnOtherwiseUsableCallForWorkflowPolicy()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, finish_reason = "tool_calls", message = new
            { role = "assistant", content = false, tool_calls = new[] { Call("id", "submit_goal_delta", "{}") } } } },
            usage = new { prompt_tokens = 7, completion_tokens = 3, total_tokens = 10 }
        }));
        var error = Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function));
        Assert.Equal("invalid_call", error.FailureCategory);
        Assert.Equal("id", Assert.Single(error.ReceivedCalls).CallId);
        Assert.NotNull(GoalLedgerObserver.SubmissionCorrection(error.FailureCategory, error.ReceivedCalls.Count > 0));
        HarnessTranscript.Validate(PrivateToolFeedback.Create(error.ReceivedCalls, "Invalid response fields; no operations applied.", "attempt_1"));
    }

    [Fact]
    public void ResourceAndIdentityFailuresRejectWholeFeedbackBeforeReplay()
    {
        Assert.Throws<ArgumentException>(() => PrivateToolFeedback.Create(
            [new("id", "invalid tool name", "{}")], "error", "attempt_1"));
        Assert.Throws<ArgumentException>(() => PrivateToolFeedback.Create(
            Enumerable.Repeat(new HarnessToolCall("id", "submit_goal_delta", "{}"), PrivateToolFeedback.MaximumCalls + 1).ToArray(), "error", "attempt_1"));
        Assert.Throws<ArgumentException>(() => PrivateToolFeedback.Create(
            [new("id", "submit_goal_delta", new string('x', HarnessProviderLimits.MaxProviderResponseBytes))], "error", "attempt_1"));
    }

    private static object Call(string id, string name, string arguments) => new
    { id, type = "function", function = new { name, arguments } };

    private static ProviderFunctionSubmissionException Reject(object[] calls)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, finish_reason = "tool_calls", message = new { role = "assistant", tool_calls = calls } } },
            usage = new { prompt_tokens = 7, completion_tokens = 3, total_tokens = 10 }
        }));
        var exception = Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function));
        Assert.Equal(new HarnessTextUsage(7, 3, 10), exception.Usage);
        return exception;
    }
}
