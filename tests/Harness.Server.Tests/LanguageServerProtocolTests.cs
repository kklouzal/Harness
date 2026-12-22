using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class LanguageServerProtocolTests
{
    private static async Task<byte[]?> ReadAsync(string wire, int maximum = 1024) =>
        await new LspMessageReader(new MemoryStream(Encoding.UTF8.GetBytes(wire)), maximum).ReadAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task FramesAreReadExactlyAcrossHeadersAndBodies()
    {
        var wire = "Content-Length: 2\r\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n{}" + "content-length: 3\r\n\r\n[1]";
        var reader = new LspMessageReader(new MemoryStream(Encoding.UTF8.GetBytes(wire)), 1024);
        Assert.Equal("{}", Encoding.UTF8.GetString((await reader.ReadAsync(TestContext.Current.CancellationToken))!));
        Assert.Equal("[1]", Encoding.UTF8.GetString((await reader.ReadAsync(TestContext.Current.CancellationToken))!));
        Assert.Null(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(LspMessageReader.Frame("{}"u8), Encoding.ASCII.GetBytes("Content-Length: 2\r\n\r\n{}"));
    }

    [Theory]
    [InlineData("Content-Length: 2000\r\n\r\n{}", "exceeds the 1024-byte limit")]
    [InlineData("Content-Type: x\r\n\r\n{}", "no Content-Length")]
    [InlineData("Content-Length: 2\r\nContent-Length: 2\r\n\r\n{}", "repeated or invalid")]
    [InlineData("Content-Length: -2\r\n\r\n{}", "repeated or invalid")]
    [InlineData("Content-Length: 2x\r\n\r\n{}", "repeated or invalid")]
    [InlineData("Content-Length: 99999999999\r\n\r\n{}", "repeated or invalid")]
    [InlineData("Content-Length: 2\nX: y\r\n\r\n{}", "invalid line ending")]
    [InlineData("X-Other: 1\r\nContent-Length: 2\r\n\r\n{}", "unsupported header")]
    [InlineData("Content-Length: 2\r\nContent-Type: a; charset=latin1\r\n\r\n{}", "charset other than UTF-8")]
    [InlineData("Content-Length: 5\r\n\r\n{}", "inside a message body")]
    [InlineData("Content-Length: 2\r\n", "inside a message header")]
    [InlineData("bogus\r\n\r\n", "malformed")]
    public async Task MalformedOrOversizedFramesAreProtocolViolations(string wire, string problem)
    {
        var failure = await Assert.ThrowsAsync<LspProtocolException>(() => ReadAsync(wire));
        Assert.Contains(problem, failure.Message);
    }

    [Fact]
    public async Task OversizedHeaderBlocksAreRejectedWithoutBuffering()
    {
        var failure = await Assert.ThrowsAsync<LspProtocolException>(() => ReadAsync("X: " + new string('a', 5000)));
        Assert.Contains("header exceeded 4096 bytes", failure.Message);
    }

    // A connection over in-memory pipes with a scripted server side.
    private sealed class Wire : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _toClient = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _clientInput;
        private readonly AnonymousPipeServerStream _fromClient = new(PipeDirection.In);
        private readonly AnonymousPipeClientStream _clientOutput;
        internal LspConnection Connection { get; }
        internal LspMessageReader ServerReader { get; }
        internal List<string> Notifications { get; } = [];

        internal int Stalls;

        internal Wire(Func<string, JsonElement?, JsonNode?> requests, TimeSpan? writeTimeout = null)
        {
            _clientInput = new AnonymousPipeClientStream(PipeDirection.In, _toClient.ClientSafePipeHandle);
            _clientOutput = new AnonymousPipeClientStream(PipeDirection.Out, _fromClient.ClientSafePipeHandle);
            Connection = new LspConnection(_clientInput, _clientOutput, 4096, requests, (method, _) => { lock (Notifications) Notifications.Add(method); },
                () => Interlocked.Increment(ref Stalls), writeTimeout);
            ServerReader = new LspMessageReader(_fromClient, 4096);
        }

        internal Task SendAsync(object message) => SendRawAsync(JsonSerializer.SerializeToUtf8Bytes(message));

        internal async Task SendRawAsync(byte[] body)
        {
            await _toClient.WriteAsync(LspMessageReader.Frame(body));
            await _toClient.FlushAsync();
        }

        internal async Task<JsonElement> ReceiveAsync()
        {
            var body = await ServerReader.ReadAsync(TestContext.Current.CancellationToken);
            return JsonDocument.Parse(body!).RootElement.Clone();
        }

        internal void CloseServerOutput() => _toClient.Dispose();

        public async ValueTask DisposeAsync()
        {
            _toClient.Dispose();
            await Connection.DisposeAsync();
            _clientInput.Dispose();
            _fromClient.Dispose();
            _clientOutput.Dispose();
        }
    }

    [Fact]
    public async Task RequestsResolveServerRequestsAreAnsweredAndTimeoutsCancel()
    {
        await using var wire = new Wire((method, _) => method == "workspace/configuration"
            ? new JsonArray(new JsonObject { ["x"] = 1 })
            : throw new LspResponseException(-32601, "unknown"));
        var token = TestContext.Current.CancellationToken;
        var pending = wire.Connection.RequestAsync("textDocument/hover", new JsonObject(), TimeSpan.FromSeconds(10), token);
        var request = await wire.ReceiveAsync();
        Assert.Equal("textDocument/hover", request.GetProperty("method").GetString());
        await wire.SendAsync(new { jsonrpc = "2.0", method = "window/logMessage", @params = new { type = 3, message = "hi" } });
        await wire.SendAsync(new { jsonrpc = "2.0", id = "s1", method = "workspace/configuration", @params = new { items = new[] { new { section = "x" } } } });
        var answer = await wire.ReceiveAsync();
        Assert.Equal("s1", answer.GetProperty("id").GetString());
        Assert.Equal(1, answer.GetProperty("result")[0].GetProperty("x").GetInt32());
        await wire.SendAsync(new { jsonrpc = "2.0", id = 7, method = "unknown/request" });
        Assert.Equal(-32601, (await wire.ReceiveAsync()).GetProperty("error").GetProperty("code").GetInt32());
        await wire.SendAsync(new { jsonrpc = "2.0", id = request.GetProperty("id").GetInt64(), result = new { contents = "ok" } });
        Assert.Equal("ok", (await pending).GetProperty("contents").GetString());
        lock (wire.Notifications) Assert.Equal(["window/logMessage"], wire.Notifications);

        var slow = wire.Connection.RequestAsync("textDocument/definition", null, TimeSpan.FromMilliseconds(200), token);
        var slowRequest = await wire.ReceiveAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => slow);
        var cancel = await wire.ReceiveAsync();
        Assert.Equal("$/cancelRequest", cancel.GetProperty("method").GetString());
        Assert.Equal(slowRequest.GetProperty("id").GetInt64(), cancel.GetProperty("params").GetProperty("id").GetInt64());

        var error = wire.Connection.RequestAsync("textDocument/rename", null, TimeSpan.FromSeconds(10), token);
        var errorRequest = await wire.ReceiveAsync();
        await wire.SendAsync(new { jsonrpc = "2.0", id = errorRequest.GetProperty("id").GetInt64(), error = new { code = -32803, message = "failed" } });
        Assert.Equal(-32803, (await Assert.ThrowsAsync<LspResponseException>(() => error)).Code);
    }

    [Fact]
    public async Task AServerThatStopsReadingIsStoppedInsteadOfBlockingWriters()
    {
        // The scripted server never reads; a 1 MiB message fills the pipe.
        await using var wire = new Wire((_, _) => null, TimeSpan.FromMilliseconds(500));
        var token = TestContext.Current.CancellationToken;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<LspProtocolException>(() =>
            wire.Connection.NotifyAsync("textDocument/didOpen", new JsonObject { ["text"] = new string('x', 1 << 20) }, token));
        Assert.Contains("did not read its input", failure.Message);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(1, wire.Stalls);
        await Assert.ThrowsAsync<LspProtocolException>(() => wire.Connection.RequestAsync("shutdown", null, TimeSpan.FromSeconds(1), token));
    }

    [Fact]
    public async Task MalformedNotificationsAreDroppedWithoutEndingTheConnection()
    {
        await using var wire = new Wire((_, _) => throw new InvalidOperationException("bad kind"));
        var token = TestContext.Current.CancellationToken;
        await wire.SendAsync(new { jsonrpc = "2.0", id = 9, method = "workspace/configuration", @params = 5 });
        Assert.Equal(-32602, (await wire.ReceiveAsync()).GetProperty("error").GetProperty("code").GetInt32());
        var pending = wire.Connection.RequestAsync("textDocument/hover", null, TimeSpan.FromSeconds(10), token);
        var request = await wire.ReceiveAsync();
        await wire.SendAsync(new { jsonrpc = "2.0", id = request.GetProperty("id").GetInt64(), result = 1 });
        Assert.Equal(1, (await pending).GetInt32());
    }

    [Fact]
    public async Task TextCutInsideASurrogatePairReadsAsAReplacementCharacter()
    {
        await using var wire = new Wire((_, _) => null);
        var pending = wire.Connection.RequestAsync("textDocument/hover", null, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var id = (await wire.ReceiveAsync()).GetProperty("id").GetInt64();
        await wire.SendRawAsync(Encoding.UTF8.GetBytes($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":"\\ud83d \ud83d\ude00 cut \ud83d"}"""));
        Assert.Equal("\\ud83d 😀 cut \uFFFD", (await pending).GetString());
    }

    [Theory]
    [InlineData("plain \\n", "plain \\n")]
    [InlineData("\\ud83d\\ude00", "\\ud83d\\ude00")]
    [InlineData("\\uD83D\\uDE00", "\\uD83D\\uDE00")]
    [InlineData("\\ud83d", "\\ufffd")]
    [InlineData("\\ude00", "\\ufffd")]
    [InlineData("\\ude00\\ud83d", "\\ufffd\\ufffd")]
    [InlineData("\\ud83d\\ud83d\\ude00", "\\ufffd\\ud83d\\ude00")]
    [InlineData("\\ud83d\\n", "\\ufffd\\n")]
    [InlineData("\\ud83dx", "\\ufffdx")]
    [InlineData("\\\\ud83d", "\\\\ud83d")]
    [InlineData("\\\\\\ud83d", "\\\\\\ufffd")]
    [InlineData("\\u00e9\\uzzzz\\ud8", "\\u00e9\\uzzzz\\ud8")]
    public void EscapesOfUnpairedSurrogatesAreRepairedInPlaceAlsoInPieces(string json, string expected)
    {
        var whole = Encoding.ASCII.GetBytes(json);
        Assert.Equal(whole.Length, JsonEscapes.RepairSurrogates(whole));
        Assert.Equal(expected, Encoding.ASCII.GetString(whole));
        // Byte by byte, as a stream may deliver it: settled bytes never change afterwards.
        var pending = new List<byte>();
        var settled = new List<byte>();
        foreach (var value in Encoding.ASCII.GetBytes(json))
        {
            pending.Add(value);
            var bytes = pending.ToArray();
            var count = JsonEscapes.RepairSurrogates(bytes, final: false);
            Assert.InRange(bytes.Length - count, 0, JsonEscapes.MaximumUnsettledBytes);
            settled.AddRange(bytes[..count]);
            pending = [.. bytes[count..]];
        }
        var rest = pending.ToArray();
        JsonEscapes.RepairSurrogates(rest);
        Assert.Equal(expected, Encoding.ASCII.GetString([.. settled, .. rest]));
    }

    [Fact]
    public async Task AnErrorReplyWithANonNumericCodeFailsOnlyItsRequest()
    {
        await using var wire = new Wire((_, _) => null);
        var token = TestContext.Current.CancellationToken;
        var failed = wire.Connection.RequestAsync("textDocument/rename", null, TimeSpan.FromSeconds(10), token);
        var request = await wire.ReceiveAsync();
        await wire.SendAsync(new { jsonrpc = "2.0", id = request.GetProperty("id").GetInt64(), error = new { code = "x", message = "m" } });
        Assert.Equal(0, (await Assert.ThrowsAsync<LspResponseException>(() => failed)).Code);
        var next = wire.Connection.RequestAsync("textDocument/hover", null, TimeSpan.FromSeconds(10), token);
        var nextRequest = await wire.ReceiveAsync();
        await wire.SendAsync(new { jsonrpc = "2.0", id = nextRequest.GetProperty("id").GetInt64(), result = 2 });
        Assert.Equal(2, (await next).GetInt32());
        Assert.False(wire.Connection.Completion.IsCompleted);
    }

    [Theory]
    [InlineData("/root/a\0b")]
    [InlineData("file:///root/a%00b")]
    public void ServerPathsWithNulAreNeverInsideTheRoot(string uri)
    {
        var decoded = uri.Replace("\\0", "\0", StringComparison.Ordinal);
        Assert.Equal(decoded, LanguageUri.Key(decoded));
        Assert.Null(LanguageUri.ToRelative(decoded, "/root"));
    }

    [Theory]
    [InlineData(int.MaxValue, "utf-32", 4)]
    [InlineData(int.MaxValue, "utf-16", 4)]
    [InlineData(1, "utf-32", 2)]
    public void ColumnsPastTheLineEndAreTheLineEnd(int character, string encoding, int expected)
    {
        Assert.Equal(expected, LanguagePositions.ToColumn("abc", character, encoding));
        Assert.Equal(int.MaxValue, LanguagePositions.ToColumn(null, int.MaxValue, encoding));
    }

    [Fact]
    public async Task EndOfOutputFailsPendingAndLaterRequests()
    {
        await using var wire = new Wire((_, _) => null);
        var token = TestContext.Current.CancellationToken;
        var pending = wire.Connection.RequestAsync("initialize", new JsonObject(), TimeSpan.FromSeconds(10), token);
        await wire.ReceiveAsync();
        wire.CloseServerOutput();
        await wire.Connection.Completion;
        await Assert.ThrowsAsync<LspProtocolException>(() => pending);
        await Assert.ThrowsAsync<LspProtocolException>(() => wire.Connection.RequestAsync("shutdown", null, TimeSpan.FromSeconds(1), token));
        Assert.Contains("output ended", wire.Connection.Fault!.Message);
    }
}
