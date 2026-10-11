using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ToolCallReplayTests
{
    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("{} trailing")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("123")]
    [InlineData("\"text\"")]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"x\":{\"y\":1,\"y\":2}}")]
    [InlineData("{\"x\":\"\\uD800\"}")]
    [InlineData("{\"x\":\"\\u0000\"}")]
    public void UnsafeArgumentsUseAnExplicitReplayEnvelopeWithoutChangingSources(string arguments)
    {
        const string content = "{\"error\":\"Rejected\",\"harnessReplay\":\"original result field\"}";
        var received = new HarnessToolCall("call", "exec", arguments);
        var replay = ToolCallReplay.Create(received);
        Assert.True(replay.ArgumentsReplaced);
        Assert.Equal("call", replay.Call.CallId);
        Assert.Equal("exec", replay.Call.Name);
        Assert.Equal("{}", replay.Call.ArgumentsJson);
        Assert.Equal(arguments, received.ArgumentsJson);
        using var envelope = JsonDocument.Parse(replay.ResultContent(content));
        Assert.True(envelope.RootElement.GetProperty("harnessReplay")
            .GetProperty("argumentsReplacedForReplay").GetBoolean());
        Assert.Equal(arguments, envelope.RootElement.GetProperty("harnessReplay")
            .GetProperty("receivedArguments").GetString());
        Assert.Equal(content, envelope.RootElement.GetProperty("receivedResult").GetString());
        var again = ToolCallReplay.Create(replay.Call);
        Assert.False(again.ArgumentsReplaced);
        Assert.Same(replay.Call, again.Call);
        Assert.Equal(replay.ResultContent(content), again.ResultContent(replay.ResultContent(content)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{ \"command\" : \"   \" }")]
    [InlineData("{\"timeout_seconds\":\"not an integer\"}")]
    [InlineData("{\"array\":[null,1,false,{\"text\":\"雪\"}]}")]
    public void ReplayableObjectArgumentsAndResultsRemainByteExact(string arguments)
    {
        var received = new HarnessToolCall("call", "exec", arguments);
        var replay = ToolCallReplay.Create(received);
        Assert.False(replay.ArgumentsReplaced);
        Assert.Same(received, replay.Call);
        const string content = "  arbitrary result\n{\"harnessReplay\":false}  ";
        Assert.Same(content, replay.ResultContent(content));
    }

    [Fact]
    public void DepthAndEscapedExpansionRemainBoundedWithoutTruncatingEvidence()
    {
        var deep = new string('[', 32) + "1" + new string(']', 32);
        var arguments = "{\"nested\":" + deep + "}";
        Assert.True(ToolCallReplay.Create(new("deep", "exec", arguments)).ArgumentsReplaced);
        var raw = new string('\u0001', 65_536);
        var replay = ToolCallReplay.Create(new("escaped", "exec", raw));
        var content = replay.ResultContent("Rejected raw document");
        using var result = JsonDocument.Parse(content);
        Assert.Equal(raw, result.RootElement.GetProperty("harnessReplay").GetProperty("receivedArguments").GetString());
        Assert.True(Encoding.UTF8.GetByteCount(content) > raw.Length);
        var aggregate = HarnessProviderLimits.MaxConversationContextContentBytes - raw.Length;
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.AddContextContentBytes(ref aggregate, content));
    }

    [Fact]
    public void DurableMixedGroupPreservesSourceIdentityAndCountGenerationWire()
    {
        var time = new DateTime(2026, 10, 6, 12, 0, 0, DateTimeKind.Utc);
        var run = Guid.NewGuid(); var assistant = Guid.NewGuid(); var turn = Guid.NewGuid();
        const string badArguments = "{\"command\":";
        const string goodArguments = "{ \"command\": \"true\" }";
        HarnessDurableMessage[] source = [new(Guid.NewGuid(), run, 0, "user", "Continue", time),
            new(assistant, run, 1, "assistant", "Working", time.AddSeconds(1))];
        HarnessDurableToolExecution[] tools = [new(Guid.NewGuid(), run, 2, "bad", "exec", badArguments,
            "{\"error\":\"Invalid JSON\"}", false, turn, assistant, time.AddSeconds(2)),
            new(Guid.NewGuid(), run, 3, "good", "exec", goodArguments, "Succeeded", false, turn, assistant, time.AddSeconds(3))];
        var messages = HarnessTranscript.Create("Policy", source, tools);
        var group = Assert.Single(messages, m => m.Kind == HarnessMessageKind.Assistant);
        Assert.Equal(assistant, group.SourceMessageId);
        Assert.Equal("Working", group.Content);
        Assert.Equal(new[] { "bad", "good" }, group.ToolCalls.Select(c => c.CallId));
        Assert.Equal("{}", group.ToolCalls[0].ArgumentsJson);
        Assert.Equal(goodArguments, group.ToolCalls[1].ArgumentsJson);
        var results = messages.Where(m => m.Kind == HarnessMessageKind.ToolResult).ToArray();
        Assert.Equal(tools.Select(t => (Guid?)t.Id), results.Select(m => m.SourceMessageId));
        Assert.Equal("Succeeded", results[1].Content);
        using var evidence = JsonDocument.Parse(results[0].Content!);
        Assert.Equal(badArguments, evidence.RootElement.GetProperty("harnessReplay").GetProperty("receivedArguments").GetString());
        Assert.Equal(tools[0].ResultContent, evidence.RootElement.GetProperty("receivedResult").GetString());
        using var count = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, false, 1));
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, true, 100));
        Assert.Equal(count.RootElement.GetProperty("messages").GetRawText(), generation.RootElement.GetProperty("messages").GetRawText());
        Assert.Equal(badArguments, tools[0].ArgumentsJson);
    }

    [Fact]
    public void RetiredPairSummaryCannotReintroduceOriginalMalformedArguments()
    {
        var run = Guid.NewGuid(); var time = DateTime.UtcNow;
        HarnessDurableMessage[] messages = [new(Guid.NewGuid(), run, 0, "user", "Continue", time)];
        HarnessDurableToolExecution[] tools = [new(Guid.NewGuid(), run, 1, "retired", "exec", "{bad retired evidence",
            "Only the published summary", true, Guid.NewGuid(), null, time)];
        var projected = HarnessTranscript.Create("Policy", messages, tools);
        var assistant = Assert.Single(projected, m => m.Kind == HarnessMessageKind.Assistant);
        Assert.Equal(HarnessTranscript.SummaryDerivedArguments(), Assert.Single(assistant.ToolCalls).ArgumentsJson);
        Assert.DoesNotContain("bad retired evidence", Assert.Single(projected, m => m.Kind == HarnessMessageKind.ToolResult).Content);
    }
}
