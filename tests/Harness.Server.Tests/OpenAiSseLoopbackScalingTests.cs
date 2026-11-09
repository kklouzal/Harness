using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Real HTTP loopback + production adapter/transport/parser replay. Run alone
// for process-wide allocation evidence; no native model or inference is called.
public sealed class OpenAiSseLoopbackScalingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ProductionAdapterLoopbackPreservesCallbacksUsageAndWireCountsWhileScaling()
    {
        output.WriteLine($"runtime={RuntimeInformation.FrameworkDescription}; arch={RuntimeInformation.ProcessArchitecture}; samples=7; warmups=2; HTTP1-loopback; synthetic-SSE; no model/backend requests");
        foreach (var lines in new[] { 0, 512, 2048, 8192 })
        {
            var bytes = BuildWire(lines);
            await using var server = new LoopbackServer(bytes);
            using var factory = new LoopbackFactory();
            var discovery = ThinkingTestConfiguration.UnavailableMetadata();
            var adapter = new LlamaCppProviderAdapter(new(factory, discovery), new(factory), new(factory, discovery), new(factory), new LlamaCppRerankTransport(factory));
            var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Loopback", ProviderTypes.LlamaCpp,
                server.BaseUrl, "model", TimeSpan.FromSeconds(30), true, 0,
                ConfigurationJson: ThinkingTestConfiguration.Boolean);
            for (var warmup = 0; warmup < 2; warmup++) await Replay(adapter, provider, bytes.Length);
            var timings = new List<double>();
            var allocations = new List<long>();
            for (var sample = 0; sample < 7; sample++)
            {
                var allocated = GC.GetTotalAllocatedBytes(precise: true);
                var started = Stopwatch.GetTimestamp();
                await Replay(adapter, provider, bytes.Length);
                timings.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                allocations.Add(GC.GetTotalAllocatedBytes(precise: true) - allocated);
            }
            timings.Sort();
            allocations.Sort();
            output.WriteLine($"lines={lines}; wire_bytes={bytes.Length}; median_ms={timings[3]:F4}; min_ms={timings[0]:F4}; max_ms={timings[^1]:F4}; median_process_alloc_bytes={allocations[3]}; min_alloc_bytes={allocations[0]}; max_alloc_bytes={allocations[^1]}");
            Assert.Equal(9, server.Requests);
        }
    }

    private static byte[] BuildWire(int lines)
    {
        const string generated = "\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok🌄\",\"reasoning_content\":\"plan\",\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]";
        var generatedFrame = lines == 0 ? "data: {" + generated + "}\n\n"
            : "data: {\n" + string.Concat(Enumerable.Repeat("data: \t\n", lines)) + "data: " + generated + "\ndata: }\n\n";
        return Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}],\"prompt_progress\":{\"total\":12,\"cache\":2,\"processed\":12,\"time_ms\":5}}\n\n"
            + generatedFrame
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15,\"prompt_tokens_details\":{\"cached_tokens\":2}},\"timings\":{\"cache_n\":2,\"prompt_n\":10,\"prompt_ms\":20,\"predicted_n\":3,\"predicted_ms\":10}}\n\n"
            + "data: [DONE]\n\n");
    }

    private static async Task Replay(LlamaCppProviderAdapter adapter, ProviderConfig provider, int expectedBytes)
    {
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var starts = new List<HarnessToolCallStart>();
        var progress = new List<HarnessProviderProgress>();
        var composition = new List<bool>();
        var bytes = 0;
        IReadOnlyList<HarnessToolDefinition> tools = [new("lookup", "Lookup fixture.",
            JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\",\"properties\":{}}"))];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var result = await adapter.TurnExecutor.ExecuteTurnAsync(provider, new(
            [HarnessMessage.User("Loopback fixture.")], provider.Model, Tools: tools, MaxCompletionTokens: 128,
            ContentDeltaCallback: delta => { content.Append(delta); return ValueTask.CompletedTask; },
            ReasoningDeltaCallback: delta => { reasoning.Append(delta); return ValueTask.CompletedTask; },
            ToolCallStartedCallback: call => { starts.Add(call); return ValueTask.CompletedTask; },
            ProviderProgressCallback: value => { progress.Add(value); return ValueTask.CompletedTask; },
            ToolCompositionCallback: value => { composition.Add(value); return ValueTask.CompletedTask; },
            ResponseProgress: amount => bytes += amount), deadline.Token);
        Assert.Equal("ok🌄", result.AssistantContent);
        Assert.Equal("ok🌄", content.ToString());
        Assert.Equal("plan", result.ReasoningContent);
        Assert.Equal("plan", reasoning.ToString());
        Assert.Equal(new HarnessToolCall("call", "lookup", "{}"), Assert.Single(result.ToolCalls));
        Assert.Equal(new HarnessToolCallStart("call", "lookup"), Assert.Single(starts));
        Assert.Equal(new HarnessProviderProgress(HarnessProviderProgressPhase.InputProcessing, 12, 2, 12, 5), Assert.Single(progress));
        Assert.Equal(new[] { true, false }, composition);
        Assert.Equal(new HarnessTurnUsage(12, 3, 2), result.Usage);
        Assert.Equal(HarnessFinishReason.ToolCalls, result.FinishReason);
        Assert.Equal(expectedBytes, bytes);
        Assert.Equal(20, result.ProviderMetrics!.InputProcessingMilliseconds);
        Assert.Equal(10, result.ProviderMetrics.GenerationMilliseconds);
    }

    private sealed class LoopbackFactory : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient client = new(new SocketsHttpHandler { UseProxy = false })
        { Timeout = Timeout.InfiniteTimeSpan };
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(OpenAiChatTransport.HttpClientName, name);
            return client;
        }
        public void Dispose() => client.Dispose();
    }

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task serving;
        private readonly byte[] response;
        private int requests;
        internal int Requests => Volatile.Read(ref requests);
        internal Uri BaseUrl { get; }

        internal LoopbackServer(byte[] body)
        {
            listener.Start();
            BaseUrl = new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            response = new byte[header.Length + body.Length];
            header.CopyTo(response, 0);
            body.CopyTo(response, header.Length);
            serving = ServeAsync();
        }

        private async Task ServeAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                await using var stream = client.GetStream();
                var headers = new List<byte>();
                var value = new byte[1];
                while (headers.Count < 16_384)
                {
                    await stream.ReadExactlyAsync(value, stop.Token);
                    headers.Add(value[0]);
                    if (headers.Count >= 4 && headers.TakeLast(4).SequenceEqual("\r\n\r\n"u8.ToArray())) break;
                }
                var text = Encoding.ASCII.GetString(headers.ToArray());
                Assert.EndsWith("\r\n\r\n", text, StringComparison.Ordinal);
                Assert.StartsWith("POST /v1/chat/completions HTTP/1.1\r\n", text, StringComparison.Ordinal);
                var lengthHeader = Assert.Single(text.Split("\r\n"), line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                var length = int.Parse(lengthHeader[(lengthHeader.IndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                Assert.InRange(length, 1, HarnessProviderLimits.MaxConversationRequestBytes);
                var request = new byte[length];
                await stream.ReadExactlyAsync(request, stop.Token);
                using var document = JsonDocument.Parse(request);
                Assert.Equal("model", document.RootElement.GetProperty("model").GetString());
                Assert.True(document.RootElement.GetProperty("stream").GetBoolean());
                Assert.True(document.RootElement.GetProperty("return_progress").GetBoolean());
                Assert.Equal("lookup", Assert.Single(document.RootElement.GetProperty("tools").EnumerateArray())
                    .GetProperty("function").GetProperty("name").GetString());
                Interlocked.Increment(ref requests);
                await stream.WriteAsync(response, stop.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try { await serving; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
            finally { stop.Dispose(); }
        }
    }
}
