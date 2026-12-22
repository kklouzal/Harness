using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed class LspProtocolException(string message) : IOException(message);

internal sealed class LspResponseException(int code, string message)
    : IOException($"Language server returned error {code}: {message}")
{
    internal int Code { get; } = code;
}

/// <summary>
/// LSP base-protocol framing (<c>Content-Length</c> headers, UTF-8 JSON bodies). The header block is
/// bounded to <see cref="MaximumHeaderBytes"/>, the body to the reader's content limit; a missing,
/// repeated, non-decimal or oversized length, an unknown header, a non-UTF-8 charset or a bare LF
/// line ending is a protocol violation that ends the connection (the stream position is no longer
/// trustworthy).
/// </summary>
internal sealed class LspMessageReader(Stream stream, int maximumContentBytes)
{
    internal const int MaximumHeaderBytes = 4_096;
    private readonly byte[] _buffer = new byte[65_536];
    private int _start;
    private int _end;

    internal int MaximumContentBytes { get; } = maximumContentBytes;

    /// <summary>Reads one message body; null at end of stream between messages.</summary>
    internal async Task<byte[]?> ReadAsync(CancellationToken cancellationToken)
    {
        var header = new List<byte>(128);
        while (true)
        {
            if (_start == _end && !await FillAsync(cancellationToken))
            {
                if (header.Count == 0) return null;
                throw new LspProtocolException("Language server output ended inside a message header.");
            }
            var value = _buffer[_start++];
            header.Add(value);
            if (header.Count > MaximumHeaderBytes)
                throw new LspProtocolException($"Language server message header exceeded {MaximumHeaderBytes} bytes.");
            if (header.Count >= 4 && header[^4] == '\r' && header[^3] == '\n' && header[^2] == '\r' && header[^1] == '\n')
                break;
        }
        var length = ParseHeader(header);
        var body = new byte[length];
        var copied = 0;
        while (copied < length)
        {
            if (_start == _end && !await FillAsync(cancellationToken))
                throw new LspProtocolException("Language server output ended inside a message body.");
            var count = Math.Min(length - copied, _end - _start);
            Buffer.BlockCopy(_buffer, _start, body, copied, count);
            _start += count;
            copied += count;
        }
        return body;
    }

    private int ParseHeader(List<byte> header)
    {
        string text;
        try { text = Encoding.ASCII.GetString(header.ToArray(), 0, header.Count - 4); }
        catch (DecoderFallbackException) { throw new LspProtocolException("Language server message header is not ASCII."); }
        int? length = null;
        foreach (var line in text.Split("\r\n"))
        {
            if (line.Contains('\n') || line.Contains('\r') || header.Any(value => value > 0x7e))
                throw new LspProtocolException("Language server message header has an invalid line ending or byte.");
            var colon = line.IndexOf(':');
            if (colon <= 0) throw new LspProtocolException("Language server message header line is malformed.");
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (length is not null || value.Length is 0 or > 10 || !value.All(char.IsAsciiDigit)
                    || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    throw new LspProtocolException("Language server message has a repeated or invalid Content-Length.");
                length = parsed;
            }
            else if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                var charset = value.Split(';').Skip(1).Select(part => part.Trim())
                    .FirstOrDefault(part => part.StartsWith("charset=", StringComparison.OrdinalIgnoreCase));
                if (charset is not null && charset[8..].Trim('"') is not ("utf-8" or "utf8" or "UTF-8"))
                    throw new LspProtocolException("Language server message uses a charset other than UTF-8.");
            }
            else throw new LspProtocolException($"Language server message has an unsupported header '{TextBounds.BoundDiagnostic(name, 40)}'.");
        }
        if (length is null) throw new LspProtocolException("Language server message has no Content-Length.");
        if (length > MaximumContentBytes)
            throw new LspProtocolException($"Language server message of {length} bytes exceeds the {MaximumContentBytes}-byte limit.");
        return length.Value;
    }

    private async Task<bool> FillAsync(CancellationToken cancellationToken)
    {
        _start = 0;
        _end = await stream.ReadAsync(_buffer, cancellationToken);
        return _end > 0;
    }

    internal static byte[] Frame(ReadOnlySpan<byte> body)
    {
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        var message = new byte[header.Length + body.Length];
        header.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(header.Length));
        return message;
    }
}

/// <summary>
/// One JSON-RPC 2.0 connection to a language server over its stdio pipes. Requests have explicit
/// timeouts (a timed-out request is cancelled with <c>$/cancelRequest</c>); server requests are
/// answered by <paramref name="handleRequest"/>; notifications go to <paramref name="handleNotification"/>.
/// The connection completes (and every pending request fails) at end of output or the first
/// protocol violation. A write that cannot finish within <see cref="WriteTimeout"/> (the server
/// stopped reading its input) calls <c>stalled</c>, which kills the process, so no caller can wait
/// on a blocked pipe indefinitely; replies to server requests are written off the read loop, so
/// output keeps draining while input is blocked.
/// </summary>
internal sealed class LspConnection : IAsyncDisposable
{
    private readonly LspMessageReader _reader;
    private readonly Stream _output;
    private readonly Func<string, JsonElement?, JsonNode?> _handleRequest;
    private readonly Action<string, JsonElement?> _handleNotification;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private readonly Action _stalled;
    private readonly TimeSpan _writeTimeout;
    private long _nextId;
    private Exception? _fault;

    internal static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    internal LspConnection(Stream input, Stream output, int maximumContentBytes,
        Func<string, JsonElement?, JsonNode?> handleRequest, Action<string, JsonElement?> handleNotification,
        Action stalled, TimeSpan? writeTimeout = null)
    {
        _writeTimeout = writeTimeout ?? WriteTimeout;
        _reader = new LspMessageReader(input, maximumContentBytes);
        _output = output;
        _handleRequest = handleRequest;
        _handleNotification = handleNotification;
        _stalled = stalled;
        Completion = Task.Run(ReadLoopAsync);
    }

    /// <summary>Completes when the server's output ends or violates the protocol.</summary>
    internal Task Completion { get; }

    internal Exception? Fault => Volatile.Read(ref _fault);

    internal async Task<JsonElement> RequestAsync(string method, JsonNode? parameters, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            if (Completion.IsCompleted) throw Closed();
            await SendAsync(Message(method, parameters, id), cancellationToken);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
            deadline.CancelAfter(timeout);
            try
            {
                return await reply.Task.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (_closed.IsCancellationRequested) throw Closed();
                await TryNotifyAsync("$/cancelRequest", new JsonObject { ["id"] = id });
                throw new TimeoutException($"Language server request {method} did not answer within {timeout.TotalSeconds:0.#} s.");
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    // A null parameters value is omitted, never sent as "params": null (some servers hang on it).
    internal Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken) =>
        SendAsync(Message(method, parameters), cancellationToken);

    private static JsonObject Message(string method, JsonNode? parameters, long? id = null)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0" };
        if (id is { } value) message["id"] = value;
        message["method"] = method;
        if (parameters is not null) message["params"] = parameters;
        return message;
    }

    private async Task TryNotifyAsync(string method, JsonNode? parameters)
    {
        try { await NotifyAsync(method, parameters, CancellationToken.None); }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
    }

    // The caller's token bounds only the wait for the write gate; a started frame is never
    // abandoned half-written. A stalled gate or write fails the connection and kills the server.
    private async Task SendAsync(JsonNode message, CancellationToken cancellationToken)
    {
        var frame = LspMessageReader.Frame(JsonSerializer.SerializeToUtf8Bytes(message));
        if (!await _writeGate.WaitAsync(_writeTimeout, cancellationToken))
            throw Stall("its input stayed blocked by an earlier message");
        try
        {
            if (_closed.IsCancellationRequested) throw Closed();
            var write = WriteFrameAsync(frame);
            if (await Task.WhenAny(write, Task.Delay(_writeTimeout, CancellationToken.None)) != write)
            {
                _ = write.ContinueWith(task => _ = task.Exception, TaskScheduler.Default);
                throw Stall($"it did not read its input for {_writeTimeout.TotalSeconds:0.#} s");
            }
            await write;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task WriteFrameAsync(byte[] frame)
    {
        await _output.WriteAsync(frame, CancellationToken.None);
        await _output.FlushAsync(CancellationToken.None);
    }

    private LspProtocolException Stall(string reason)
    {
        var failure = new LspProtocolException($"Language server was stopped because {reason}.");
        Interlocked.CompareExchange(ref _fault, failure, null);
        _closed.Cancel();
        _stalled();
        return failure;
    }

    private async Task ReplyAsync(JsonNode reply)
    {
        try { await SendAsync(reply, _closed.Token); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The connection is failing; its completion reports the cause.
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _reader.ReadAsync(_closed.Token) is { } body)
            {
                JsonEscapes.RepairSurrogates(body);
                JsonDocument document;
                try { document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 128 }); }
                catch (JsonException exception)
                {
                    throw new LspProtocolException("Language server sent a message that is not JSON: " + exception.Message);
                }
                using (document) Dispatch(document.RootElement);
            }
            Interlocked.CompareExchange(ref _fault, new LspProtocolException("Language server output ended."), null);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            Interlocked.CompareExchange(ref _fault, new LspProtocolException("Language server connection was closed."), null);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            Interlocked.CompareExchange(ref _fault, exception, null);
        }
        finally
        {
            _closed.Cancel();
            var failure = Closed();
            foreach (var pending in _pending.Values) pending.TrySetException(failure);
        }
    }

    private void Dispatch(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
            throw new LspProtocolException("Language server sent a JSON-RPC message that is not an object.");
        var hasMethod = message.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String;
        var hasId = message.TryGetProperty("id", out var idElement)
                    && idElement.ValueKind is JsonValueKind.Number or JsonValueKind.String;
        JsonElement? parameters = message.TryGetProperty("params", out var parametersElement) ? parametersElement.Clone() : null;
        if (hasMethod && hasId)
        {
            JsonNode? result;
            JsonObject? error = null;
            try { result = _handleRequest(methodElement.GetString()!, parameters); }
            catch (LspResponseException exception)
            {
                result = null;
                error = new JsonObject { ["code"] = exception.Code, ["message"] = exception.Message };
            }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException)
            {
                // Malformed parameters of one request do not end the connection.
                result = null;
                error = new JsonObject { ["code"] = -32602, ["message"] = "Invalid params." };
            }
            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(idElement.GetRawText()) };
            if (error is null) reply["result"] = result;
            else reply["error"] = error;
            _ = ReplyAsync(reply);
        }
        else if (hasMethod)
        {
            try { _handleNotification(methodElement.GetString()!, parameters); }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException)
            {
                // A notification with unexpected value kinds is dropped, not a connection failure.
            }
        }
        else if (hasId && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out var id)
                 && _pending.TryGetValue(id, out var pending))
        {
            if (message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.Number
                           && codeElement.TryGetInt32(out var parsed) ? parsed : 0;
                var text = error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String
                    ? messageElement.GetString()! : "unknown error";
                pending.TrySetException(new LspResponseException(code, TextBounds.BoundDiagnostic(text, 500)));
            }
            else pending.TrySetResult(message.TryGetProperty("result", out var result) ? result.Clone() : default);
        }
        // Responses to unknown or cancelled ids are ignored.
    }

    private LspProtocolException Closed() =>
        new("Language server connection is closed: " + (Fault?.Message ?? "no further output"));

    public async ValueTask DisposeAsync()
    {
        _closed.Cancel();
        try { await Completion; }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException) { }
        // _closed and _writeGate stay undisposed: late callers must observe
        // "closed", not ObjectDisposedException; neither holds native resources.
    }
}
