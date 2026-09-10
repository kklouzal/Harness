using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class StreamingTextBoundaryTests
{
    [Theory]
    [InlineData("content")]
    [InlineData("reasoning_content")]
    [InlineData("reasoning")]
    [InlineData("role")]
    [InlineData("finish_reason")]
    [InlineData("id")]
    [InlineData("type")]
    [InlineData("name")]
    [InlineData("arguments")]
    public async Task MalformedStringKeepsTheAcceptedPrefixAndIsNotPublished(string field)
    {
        foreach (var invalid in new[] { "\\uD800", "\\uDC00", "\\u0000" })
        {
            var deltas = new List<string>();
            var starts = new List<OpenAiChatStreamParser.ProviderToolCallStart>();
            var prefix = Chunk("{\"content\":\"accepted\",\"reasoning_content\":\"earlier\"}");
            var suffix = InvalidChunk(field, invalid);
            var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
                OpenAiChatStreamParser.ParseAsync(
                    new MemoryStream(Encoding.UTF8.GetBytes(prefix + suffix)),
                    onContentDelta: (text, _) => { deltas.Add(text); return ValueTask.CompletedTask; },
                    onToolCallStarted: (call, _) => { starts.Add(call); return ValueTask.CompletedTask; }));

            Assert.Equal("accepted", exception.PartialTurn.Content);
            Assert.Equal("earlier", exception.PartialTurn.ReasoningContent);
            Assert.Equal(["accepted"], deltas);
            Assert.Empty(starts);
            Assert.True(TextBounds.IsPersistable(exception.Message));
            Assert.DoesNotContain(invalid, exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ValidSupplementaryCharactersAndEscapedToolInputKeepTheirExactMeaning()
    {
        var stream = Chunk("{\"content\":\"a\\uD83D\\uDE00b\",\"reasoning\":\"\\uD83D\\uDE00\"}")
            + Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"file_create\",\"arguments\":\"{\\\"content\\\":\\\"\\\\u0000\\\"}\"}}]}", "tool_calls")
            + "data: [DONE]\n\n";
        var result = await OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(stream)));
        Assert.Equal("a😀b", result.Content);
        Assert.Equal("😀", result.ReasoningContent);
        Assert.Equal("{\"content\":\"\\u0000\"}", Assert.Single(result.ToolCalls).ArgumentsJson);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("reasoning")]
    [InlineData("tool")]
    public async Task SubscriberFailureKeepsItsIdentity(string kind)
    {
        var failure = new InvalidOperationException("subscriber failure");
        var stream = Chunk("{\"content\":\"answer\",\"reasoning\":\"thought\",\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}}]}", "tool_calls")
            + "data: [DONE]\n\n";
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(stream)),
                onContentDelta: (_, _) => kind == "content" ? ValueTask.FromException(failure) : ValueTask.CompletedTask,
                onReasoningDelta: (_, _) => kind == "reasoning" ? ValueTask.FromException(failure) : ValueTask.CompletedTask,
                onToolCallStarted: (_, _) => kind == "tool" ? ValueTask.FromException(failure) : ValueTask.CompletedTask));
        Assert.Same(failure, actual);
    }

    private static string InvalidChunk(string field, string value)
    {
        if (field == "finish_reason") return Chunk("{}", value);
        if (field is "content" or "reasoning_content" or "reasoning" or "role")
            return Chunk("{\"" + field + "\":\"" + value + "\"}");
        var id = field == "id" ? value : "call";
        var type = field == "type" ? value : "function";
        var name = field == "name" ? value : "exec";
        var arguments = field == "arguments" ? value : "{}";
        return Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"" + id
            + "\",\"type\":\"" + type + "\",\"function\":{\"name\":\"" + name
            + "\",\"arguments\":\"" + arguments + "\"}}]}");
    }

    private static string Chunk(string delta, string? finish = null) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":"
        + (finish is null ? "null" : "\"" + finish + "\"") + "}]}\n\n";
}
