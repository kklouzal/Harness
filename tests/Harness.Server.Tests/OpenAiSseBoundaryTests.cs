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

    // Lines are scanned in whole segments and only a line split across reads is
    // carried over. Every read size must give the same turn and the same deltas.
    [Fact]
    public async Task EveryReadSplitYieldsTheSameTurnAndDeltas()
    {
        var wire = Encoding.UTF8.GetBytes(
            ":comment🌄\r\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}]}\r\n\r\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"plan🌄\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"choices\":[{\"index\":0,\n"
            + "data: \"delta\":{\"content\":\"Ха🌄 <b>\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\r\n\r\n"
            + "data: [DONE]\r\n\r\n");
        var expected = await ParseAll(new MemoryStream(wire));
        Assert.Equal("Ха🌄 <b>done", expected.Turn.Content);
        Assert.Equal("plan🌄", expected.Turn.ReasoningContent);
        for (var chunk = 1; chunk <= wire.Length; chunk++)
        {
            var actual = await ParseAll(new ShortReadStream(wire, chunk));
            Assert.Equal(expected.Turn.Content, actual.Turn.Content);
            Assert.Equal(expected.Turn.ReasoningContent, actual.Turn.ReasoningContent);
            Assert.Equal(expected.Turn.FinishReason, actual.Turn.FinishReason);
            Assert.Empty(actual.Turn.ToolCalls);
            Assert.Equal(expected.Deltas, actual.Deltas);
        }

        static async Task<(OpenAiChatStreamParser.ProviderTurn Turn, List<string> Deltas)> ParseAll(Stream stream)
        {
            var deltas = new List<string>();
            var turn = await OpenAiChatStreamParser.ParseAsync(stream,
                (delta, _) => { deltas.Add("c:" + delta); return ValueTask.CompletedTask; },
                (delta, _) => { deltas.Add("r:" + delta); return ValueTask.CompletedTask; });
            return (turn, deltas);
        }
    }

    // Events are parsed in place from one reused frame buffer. A frame's document is still read after a
    // subscriber awaits (the tool call and finish follow the content), so neither the next event nor a
    // read that reuses the transport buffer may overwrite that frame before its document is disposed.
    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(8192)]
    public async Task AFrameStaysIntactWhileItsDocumentIsInUse(int chunk)
    {
        static string Event(int index) =>
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"part" + index + " \",\"tool_calls\":[{\"index\":" + index
            + ",\"id\":\"call" + index + "\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{\\\"n\\\":" + index
            + "}\"}}]},\"finish_reason\":" + (index == 2 ? "\"tool_calls\"" : "null") + "}]}\n\n";
        var wire = Encoding.UTF8.GetBytes(Event(0) + Event(1) + Event(2) + Done);
        var seen = new List<string>();
        var turn = await OpenAiChatStreamParser.ParseAsync(new ScribblingStream(wire, chunk),
            async (delta, _) =>
            {
                seen.Add("c:" + delta);
                await Task.Delay(1, TestContext.Current.CancellationToken);
            },
            onToolCallStarted: async (call, _) =>
            {
                seen.Add("t:" + call.Id);
                await Task.Yield();
            });
        Assert.Equal(["c:part0 ", "t:call0", "c:part1 ", "t:call1", "c:part2 ", "t:call2"], seen);
        Assert.Equal("part0 part1 part2 ", turn.Content);
        Assert.Equal([("call0", "{\"n\":0}"), ("call1", "{\"n\":1}"), ("call2", "{\"n\":2}")],
            turn.ToolCalls.Select(call => (call.Id, call.ArgumentsJson)));
    }

    // Every SSE line must be strict UTF-8, comments included, whichever way reads split
    // it; nothing of the bad line or after it reaches the run.
    [Theory]
    [InlineData(1)]
    [InlineData(8192)]
    public async Task InvalidUtf8AnywhereInTheStreamIsAProtocolViolation(int chunk)
    {
        var accepted = Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"kept🌄\"},\"finish_reason\":null}]}\n\n");
        byte[][] invalid =
        [
            [.. "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"bad"u8, 0xFF, .. "\"},\"finish_reason\":\"stop\"}]}\n\n"u8],
            [.. ":comment "u8, 0xC3, 0x28, .. "\n"u8],
            // A sequence cut off by the line's end (a truncated four-byte emoji).
            [.. "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"x"u8, 0xF0, 0x9F, 0x8C, .. "\n\n"u8]
        ];
        foreach (var bad in invalid)
        {
            var output = new List<string>();
            var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
                OpenAiChatStreamParser.ParseAsync(new ShortReadStream([.. accepted, .. bad, .. Encoding.UTF8.GetBytes(Done)], chunk),
                    (delta, _) => { output.Add(delta); return ValueTask.CompletedTask; }));
            Assert.Equal("llama.cpp returned invalid UTF-8 in its SSE stream.", failure.Message);
            Assert.Equal("kept🌄", failure.PartialTurn.Content);
            Assert.Equal(["kept🌄"], output);
        }
    }

    // The line limit counts every byte before the newline, a trailing CR included,
    // wherever the reads split the line.
    [Theory]
    [InlineData(7)]
    [InlineData(8192)]
    [InlineData(int.MaxValue)]
    public async Task LineLimitIsExactAcrossReadSplits(int chunk)
    {
        var atLimit = ":" + new string('x', OpenAiChatStreamParser.MaxLineBytes - 1);
        var turn = await OpenAiChatStreamParser.ParseAsync(new ShortReadStream(Encoding.UTF8.GetBytes(atLimit + "\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n" + Done), chunk));
        Assert.Equal("ok", turn.Content);
        foreach (var over in new[] { atLimit + "x\n", atLimit + "\r\n" })
        {
            var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
                OpenAiChatStreamParser.ParseAsync(new ShortReadStream(Encoding.UTF8.GetBytes(over + Done), chunk)));
            Assert.Contains("line exceeded", failure.Message, StringComparison.Ordinal);
        }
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

    // Fills the whole caller buffer with junk before each short read, so bytes the parser kept
    // referring to inside it (instead of copying) would change under it.
    private sealed class ScribblingStream(byte[] bytes, int chunkSize) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Fill((byte)'#');
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
        }
    }

    private sealed class ShortReadStream(byte[] bytes, int chunkSize) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkSize)], cancellationToken);
    }
}
