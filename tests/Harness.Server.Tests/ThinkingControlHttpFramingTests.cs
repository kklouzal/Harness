using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ThinkingControlHttpFramingTests
{
    [Fact]
    public async Task TensorFoldDiscoversThinkingThroughContentLengthOnlyHttpEndpoint()
    {
        await using var server = new TokenizerServer();
        var discovery = new ThinkingControlDiscovery(new Factory());
        var provider = Provider(server);
        var control = await discovery.ResolveAsync(provider, TestContext.Current.CancellationToken);

        Assert.Equal("enable_thinking", control.Keyword);
        Assert.Equal("native-metadata", control.Source);
        Assert.Equal(12, server.Requests.Count);
        Assert.All(server.Requests, AssertValidTokenizationRequest);
        Assert.Equal(control, await discovery.ResolveAsync(provider, TestContext.Current.CancellationToken));
        Assert.Equal(12, server.Requests.Count);
    }

    [Fact]
    public async Task TensorFoldCanonicalEffortsUseKnownLengthBodiesAndRetainEqualRenders()
    {
        await using var server = new TokenizerServer();
        var discovery = new ThinkingControlDiscovery(new Factory());
        var provider = Provider(server);

        var efforts = await discovery.ResolveReasoningEffortsAsync(provider, TestContext.Current.CancellationToken);

        Assert.Equal(["off", "low", "medium", "xhigh"], efforts);
        Assert.Equal(12, server.Requests.Count);
        Assert.All(server.Requests, AssertValidTokenizationRequest);
        Assert.Equal(["low", "medium", "xhigh"], server.Requests
            .Where(request => request.Body.TryGetProperty("reasoning_effort", out _))
            .Select(request => request.Body.GetProperty("reasoning_effort").GetString()).Distinct().ToArray());
        var count = server.Requests.Count;
        Assert.Equal(efforts, await discovery.ResolveReasoningEffortsAsync(provider with { }, TestContext.Current.CancellationToken));
        Assert.Equal(count, server.Requests.Count);
    }

    private static void AssertValidTokenizationRequest(CapturedRequest request)
    {
        Assert.Equal("POST /v1/tokenize HTTP/1.1", request.RequestLine);
        Assert.False(request.Chunked);
        Assert.Equal(request.BodyBytes, request.ContentLength);
        Assert.InRange(request.BodyBytes, 1, 8192);
        Assert.StartsWith("application/json", request.ContentType);
        // Tokens, or the rendered text that shows whether the template keeps earlier reasoning.
        Assert.True(request.Body.GetProperty(request.Body.TryGetProperty("return_prompt", out _) ? "return_prompt" : "return_tokens").GetBoolean());
        Assert.Equal("user", request.Body.GetProperty("messages").EnumerateArray().Last().GetProperty("role").GetString());
        Assert.Equal("model", request.Body.GetProperty("model").GetString());
    }

    private static ProviderConfig Provider(TokenizerServer server) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "local wire test", ProviderTypes.TensorFold,
            new Uri(server.BaseUrl, "v1/"), "model", TimeSpan.FromSeconds(10), true, 0);

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SocketsHttpHandler { UseProxy = false });
    }

    private sealed record CapturedRequest(string RequestLine, bool Chunked, int? ContentLength,
        string? ContentType, int BodyBytes, JsonElement Body);

    // Uses a real TCP connection: mock handlers do not exercise HttpClient's wire framing.
    // Only the fixed ASCII discovery fixture is accepted; no external service is contacted.
    private sealed class TokenizerServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(30));
        private readonly Task serving;
        internal Uri BaseUrl { get; }
        internal ConcurrentQueue<CapturedRequest> Requests { get; } = new();

        internal TokenizerServer()
        {
            listener.Start(1);
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            BaseUrl = new Uri($"http://127.0.0.1:{endpoint.Port}/");
            serving = ServeAsync(lifetime.Token);
        }

        private async Task ServeAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync(token) ?? throw new IOException("Missing test request line.");
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var headerBytes = requestLine.Length;
                    while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                    {
                        headerBytes = checked(headerBytes + line.Length);
                        if (headerBytes > 8192) throw new IOException("Test headers exceeded their byte bound.");
                        var separator = line.IndexOf(':');
                        if (separator <= 0) throw new IOException("Malformed test header.");
                        headers.Add(line[..separator], line[(separator + 1)..].Trim());
                    }
                    var chunked = headers.ContainsKey("Transfer-Encoding");
                    var length = headers.TryGetValue("Content-Length", out var declared)
                        && int.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                        ? count : (int?)null;
                    if (chunked || length is not (> 0 and <= 8192))
                    {
                        await RespondAsync(stream, "400 Bad Request", "{}", token);
                        continue;
                    }
                    var body = new char[length.Value];
                    var offset = 0;
                    while (offset < body.Length)
                    {
                        var read = await reader.ReadAsync(body.AsMemory(offset), token);
                        if (read == 0) throw new IOException("Incomplete test body.");
                        offset += read;
                    }
                    using var document = JsonDocument.Parse(new string(body));
                    var root = document.RootElement;
                    Requests.Enqueue(new(requestLine, chunked, length, headers.GetValueOrDefault("Content-Type"),
                        body.Length, root.Clone()));
                    if (Requests.Count > 32) throw new IOException("Too many discovery test requests.");
                    if (root.TryGetProperty("reasoning_effort", out var effort)
                        && effort.GetString() is not ("low" or "medium" or "xhigh"))
                        throw new IOException("Unexpected canonical discovery effort.");
                    var enabled = !root.TryGetProperty("chat_template_kwargs", out var kwargs)
                        || !kwargs.TryGetProperty("enable_thinking", out var flag) || flag.GetBoolean();
                    await RespondAsync(stream, "200 OK", JsonSerializer.Serialize(new
                    {
                        tokens = new[] { enabled ? 1 : 0 },
                        count = 1,
                        model = "model",
                        context_length = 8192,
                        harness_tokenizer_version = 1,
                        capabilities = new
                        {
                            thinking_control = new { keyword = "enable_thinking", on_value = true, off_value = false, top_level = false },
                            reasoning_efforts = new[] { "low", "medium", "xhigh" }
                        }
                    }), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private static async Task RespondAsync(NetworkStream stream, string status, string json, CancellationToken token)
        {
            var response = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}");
            await stream.WriteAsync(response, token);
            await stream.FlushAsync(token);
        }

        public async ValueTask DisposeAsync()
        {
            await lifetime.CancelAsync();
            try { await serving; }
            finally
            {
                listener.Stop();
                lifetime.Dispose();
            }
        }
    }
}
