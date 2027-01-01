using System.Globalization;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Server.Tests;

/// <summary>
/// What a live scenario sends to the model server, and the bounds it keeps there, because the server belongs to somebody
/// else. Requests go only to the server the scenario names, and only to what a conversation needs: its health, its models,
/// the tokenizer and chat completions. At most <see cref="MaximumAtOnce"/> are under way in this process, and after
/// <see cref="MaximumRefusals"/> answers in a row with 429 or 5xx nothing more is sent (<see cref="Stopped"/>).
/// With a directory, every request is kept there: one line of traffic.jsonl with its times and tokens, and for a chat
/// completion the request and the answer as they were (NNNN.request.json.gz, NNNN.response.gz). The handler stands before the
/// one that adds the credential, so no record holds it. With a window, the server's context length is reported as that size:
/// a conversation is then summarized as early as on a server with so small a window.
/// </summary>
internal sealed class LiveTraffic(Uri server, string? directory = null, int? window = null)
{
    // More only where the server's owner allows it.
    internal static readonly int MaximumAtOnce = Environment.GetEnvironmentVariable("HARNESS_TEST_LIVE_AT_ONCE") is { Length: > 0 } allowed ? int.Parse(allowed, CultureInfo.InvariantCulture) : 2;
    internal const int MaximumRefusals = 3;
    private static readonly string[] Paths = ["/health", "/v1/models", "/v1/tokenize", "/v1/chat/completions"];
    private static readonly SemaphoreSlim AtOnce = new(MaximumAtOnce, MaximumAtOnce);
    private static int _refusals;
    private readonly Lock _sync = new();
    private int _number;

    /// <summary>The server refused several requests in a row, so this process sends it nothing more.</summary>
    internal static bool Stopped => Volatile.Read(ref _refusals) >= MaximumRefusals;

    /// <summary>The number of the last request so far; the ones of a step are those after the number before it.</summary>
    internal int Number => Volatile.Read(ref _number);

    /// <summary>Bounds and records by HARNESS_TEST_LIVE_TRAFFIC, a directory; null when it is not set.</summary>
    internal static LiveTraffic? FromEnvironment(string server) =>
        Environment.GetEnvironmentVariable("HARNESS_TEST_LIVE_TRAFFIC") is { Length: > 0 } directory
            ? new(new Uri(server), Path.Combine(directory, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"))) : null;

    internal void Attach(IServiceCollection services) =>
        services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler(() => new Handler(this)));

    internal sealed class Handler(LiveTraffic traffic) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            traffic.SendAsync(request, base.SendAsync, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken token)
    {
        var uri = request.RequestUri!;
        if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), server.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            || !Paths.Contains(uri.AbsolutePath, StringComparer.Ordinal))
            throw new HttpRequestException("A live scenario sends nothing to this address.", null, HttpStatusCode.NotFound);
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(token);
        var chat = uri.AbsolutePath == "/v1/chat/completions";
        var asked = Stopwatch.GetTimestamp();
        await AtOnce.WaitAsync(token);
        var entry = new Entry(this, Interlocked.Increment(ref _number), uri.AbsolutePath, chat, Stopwatch.GetElapsedTime(asked));
        try
        {
            if (Stopped) throw new HttpRequestException("The server refused several requests in a row: nothing more is sent.", null, HttpStatusCode.ServiceUnavailable);
            if (chat) entry.Keep("request.json.gz", body!);
            var response = await send(request, token);
            entry.Answered(response.StatusCode);
            if (chat)
            {
                var stream = await response.Content.ReadAsStreamAsync(token);
                response.Content = Same(response.Content, new StreamContent(new Tee(stream, entry)));
                return response;
            }
            var answer = await response.Content.ReadAsByteArrayAsync(token);
            if (window is { } size && response.IsSuccessStatusCode) answer = Resize(answer, size);
            response.Content = Same(response.Content, new ByteArrayContent(answer));
            entry.Finish(answer);
            return response;
        }
        catch (Exception failure)
        {
            entry.Finish(null, failure.GetType().Name);
            throw;
        }
    }

    private static HttpContent Same(HttpContent from, HttpContent to)
    {
        foreach (var header in from.Headers.Where(header => header.Key != "Content-Length"))
            to.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return to;
    }

    private static byte[] Resize(byte[] answer, int window)
    {
        if (JsonNode.Parse(answer) is not JsonObject root) return answer;
        Smaller(root, "context_length");
        foreach (var model in (root["data"] as JsonArray ?? []).OfType<JsonObject>()) Smaller(model, "max_model_len");
        return JsonSerializer.SerializeToUtf8Bytes(root);

        void Smaller(JsonObject holder, string name)
        {
            if (holder[name] is JsonValue value && value.TryGetValue<int>(out var size) && size > window) holder[name] = window;
        }
    }

    // One request: holds its place among those at once until its answer was read to the end or given up.
    private sealed class Entry(LiveTraffic traffic, int number, string path, bool chat, TimeSpan waited)
    {
        private readonly DateTime _at = DateTime.UtcNow;
        private readonly long _started = Stopwatch.GetTimestamp();
        private double? _headers, _first;
        private int? _status;
        private int _finished;

        internal void Answered(HttpStatusCode status)
        {
            _status = (int)status;
            _headers = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            if (_status is 429 or >= 500) Interlocked.Increment(ref _refusals);
            // Only an answered chat completion shows that the server works again, not its health page.
            else if (chat && !Stopped) Interlocked.Exchange(ref _refusals, 0);
        }

        internal void FirstBytes() => _first ??= Stopwatch.GetElapsedTime(_started).TotalMilliseconds;

        internal void Keep(string name, byte[] content)
        {
            if (traffic.Directory is not { } directory) return;
            System.IO.Directory.CreateDirectory(directory);
            using var file = new GZipStream(File.Create(Path.Combine(directory, $"{number:0000}.{name}")), CompressionLevel.Fastest);
            file.Write(content);
        }

        internal void Finish(byte[]? answer, string? error = null)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;
            AtOnce.Release();
            if (traffic.Directory is not { } directory) return;
            if (chat && answer is not null) Keep("response.gz", answer);
            var usage = chat && answer is not null ? Usage(answer) : null;
            System.IO.Directory.CreateDirectory(directory);
            var line = JsonSerializer.Serialize(new
            {
                n = number, at = _at, path, status = _status, error,
                waitedMs = Math.Round(waited.TotalMilliseconds), headersMs = Round(_headers), firstMs = Round(_first),
                totalMs = Round(Stopwatch.GetElapsedTime(_started).TotalMilliseconds), usage
            });
            lock (traffic._sync) File.AppendAllText(Path.Combine(directory, "traffic.jsonl"), line + "\n");
        }

        private static double? Round(double? value) => value is { } number ? Math.Round(number, 1) : null;

        // The usage of a plain answer, or the last one of a stream.
        private static JsonNode? Usage(byte[] answer)
        {
            JsonNode? usage = null;
            foreach (var line in Encoding.UTF8.GetString(answer).Split('\n'))
            {
                var text = line.StartsWith("data:", StringComparison.Ordinal) ? line[5..].Trim() : line.Trim();
                if (!text.StartsWith('{') || !text.Contains("\"usage\"", StringComparison.Ordinal)) continue;
                try { usage = (JsonNode.Parse(text) as JsonObject)?["usage"]?.DeepClone() ?? usage; }
                catch (JsonException) { }
            }
            return usage;
        }
    }

    private string? Directory => directory;

    private sealed class Tee(Stream source, Entry entry) : Stream
    {
        private readonly MemoryStream _copy = new();

        private int Seen(ReadOnlySpan<byte> read)
        {
            if (read.Length == 0) entry.Finish(_copy.ToArray());
            else
            {
                entry.FirstBytes();
                _copy.Write(read);
            }
            return read.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => Seen(buffer.AsSpan(offset, source.Read(buffer, offset, count)));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            return Seen(buffer.Span[..read]);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            // A reader may stop after the last event without reading the end, or give up.
            if (disposing)
            {
                entry.Finish(_copy.ToArray());
                source.Dispose();
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
