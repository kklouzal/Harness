using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class OpenAiSseBoundaryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactMultilineUtf8FrameLimitIncludesOnlyDataValuesAndTheirNewlines(bool crlf)
    {
        var (first, second) = SizedFrame(OpenAiChatStreamParser.MaxFrameBytes);
        // Independent full-payload oracle, not the production incremental counter.
        Assert.Equal(OpenAiChatStreamParser.MaxFrameBytes, Encoding.UTF8.GetByteCount(first + "\n" + second));
        var newline = crlf ? "\r\n" : "\n";
        var wire = ":ignored🌄" + newline + "data: " + first + newline
            + ":ignored between data lines" + newline + "data:" + second + newline + newline
            + "data: [DONE]" + newline + newline;
        var bytes = Encoding.UTF8.GetBytes(wire);
        var responseBytes = 0;
        var output = new List<string>();
        var turn = await OpenAiChatStreamParser.ParseAsync(
            new ShortReadStream(bytes, 997),
            (delta, _) => { output.Add(delta); return ValueTask.CompletedTask; },
            onResponseBytes: count => responseBytes += count);
        Assert.Equal("ok🌄", turn.Content);
        Assert.Equal(["ok🌄"], output);
        Assert.Equal(bytes.Length, responseBytes);
    }

    [Fact]
    public async Task OneUtf8ByteBeyondMultilineFrameLimitFailsBeforeOutputOrUnboundedAppend()
    {
        var (first, second) = SizedFrame(OpenAiChatStreamParser.MaxFrameBytes + 1);
        Assert.Equal(OpenAiChatStreamParser.MaxFrameBytes + 1, Encoding.UTF8.GetByteCount(first + "\n" + second));
        var output = new List<string>();
        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes("data: " + first + "\ndata: " + second + "\n\n" + Done)),
                (delta, _) => { output.Add(delta); return ValueTask.CompletedTask; }));
        Assert.Contains("frame exceeded", failure.Message, StringComparison.Ordinal);
        Assert.Null(failure.PartialTurn.Content);
        Assert.Empty(output);
    }

    [Fact]
    public async Task FrameByteCounterResetsAfterEveryDispatchedFrame()
    {
        var (first, second) = SizedFrame(OpenAiChatStreamParser.MaxFrameBytes, finish: "null");
        var bytes = Encoding.UTF8.GetBytes("data: " + first + "\ndata: " + second + "\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"!\"},\"finish_reason\":\"stop\"}]}\n\n" + Done);
        var turn = await OpenAiChatStreamParser.ParseAsync(new MemoryStream(bytes));
        Assert.Equal("ok🌄!", turn.Content);
    }

    [Fact]
    public async Task EmptyDataLinesRetainTheirExactSseNewlinesAroundValidJson()
    {
        var wire = "data:\ndata: {\"choices\":[{\"index\":0,\ndata:\ndata: \"delta\":{\"content\":\"ok🌄\"},"
            + "\"finish_reason\":\"stop\"}]}\ndata:\n\n" + Done;
        var bytes = Encoding.UTF8.GetBytes(wire);
        var turn = await OpenAiChatStreamParser.ParseAsync(new ShortReadStream(bytes, 1));
        Assert.Equal("ok🌄", turn.Content);
    }

    [Theory]
    [InlineData("data:\n\n")]
    [InlineData("data: \n\n")]
    public async Task EmptyDataEventIsNotSilentlyIgnoredBeforeALaterValidCompletion(string empty)
    {
        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(empty
                + "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"later\"},\"finish_reason\":\"stop\"}]}\n\n" + Done))));
        Assert.Contains("invalid JSON", failure.Message, StringComparison.Ordinal);
        Assert.Null(failure.PartialTurn.Content);
    }

    [Theory]
    [InlineData("{\"choices\":[],\"choices\":[{\"index\":0,\"delta\":{\"content\":\"bad\"},\"finish_reason\":\"stop\"}]}")]
    [InlineData("{\"choices\":[{\"index\":1,\"index\":0,\"delta\":{\"content\":\"bad\"},\"finish_reason\":\"stop\"}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{},\"delta\":{\"content\":\"bad\"},\"finish_reason\":\"stop\"}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"private\",\"content\":\"bad\"},\"finish_reason\":\"stop\"}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"reasoning\":\"private\",\"reasoning\":\"bad\"},\"finish_reason\":\"stop\"}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"private\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"bad\"},\"finish_reason\":null,\"finish_reason\":\"stop\"}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"bad\"},\"finish_reason\":\"stop\"}],\"opaque\":{\"value\":1,\"value\":2}}")]
    public async Task DuplicateChunkPropertiesFailBeforeCallbacksAndRetainOnlyEarlierValidatedOutput(string invalid)
    {
        var callbacks = new List<string>();
        var bytes = Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"prefix\"},\"finish_reason\":null}]}\n\n"
            + "data: " + invalid + "\n\n" + Done);
        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new ShortReadStream(bytes, 17),
                (delta, _) => { callbacks.Add(delta); return ValueTask.CompletedTask; }));
        Assert.Equal("prefix", failure.PartialTurn.Content);
        Assert.Equal(["prefix"], callbacks);
        Assert.DoesNotContain("private", failure.Message, StringComparison.Ordinal);
    }

    private static (string First, string Second) SizedFrame(int bytes, string finish = "\"stop\"")
    {
        var firstPrefix = "{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok🌄\"},\"finish_reason\":" + finish + "}],\"padding0\":\"";
        const string firstSuffix = "🌄\",";
        const string secondPrefix = "\"padding1\":\"";
        const string secondSuffix = "\"}";
        var fixedBytes = Encoding.UTF8.GetByteCount(firstPrefix + firstSuffix + "\n" + secondPrefix + secondSuffix);
        var padding = bytes - fixedBytes;
        Assert.True(padding >= 0);
        var first = firstPrefix + new string('x', padding / 2) + firstSuffix;
        var second = secondPrefix + new string('x', padding - padding / 2) + secondSuffix;
        Assert.True(Encoding.UTF8.GetByteCount("data: " + first) <= OpenAiChatStreamParser.MaxLineBytes);
        Assert.True(Encoding.UTF8.GetByteCount("data: " + second) <= OpenAiChatStreamParser.MaxLineBytes);
        return (first, second);
    }

    private const string Done = "data: [DONE]\n\n";

    private sealed class ShortReadStream(byte[] bytes, int chunkSize) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
    }
}
