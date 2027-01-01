using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class TensorFoldClientTimingTests
{
    [Theory]
    [InlineData("content")]
    [InlineData("reasoning")]
    [InlineData("tool-name")]
    [InlineData("tool-arguments")]
    public async Task ClientTimingStartsAfterDiscoveryAndStopsBeforeSubscriberDelay(string kind)
    {
        var clock = new TelemetryTestClock();
        var tool = kind.StartsWith("tool", StringComparison.Ordinal);
        var role = tool
            ? "{\"role\":\"assistant\",\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\"}]}"
            : "{\"role\":\"assistant\",\"content\":\"\"}";
        var first = kind switch
        {
            "reasoning" => "{\"reasoning_content\":\"thought\"}",
            "tool-name" => "{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"lookup\"}}]}",
            "tool-arguments" => "{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\"}}]}",
            _ => "{\"content\":\"answer\"}"
        };
        var rest = kind switch
        {
            "reasoning" => "{\"content\":\"answer\"}",
            "tool-name" => "{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{}\"}}]}",
            "tool-arguments" => "{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"lookup\",\"arguments\":\"}\"}}]}",
            _ => "{}"
        };
        var discoveryCalls = 0;
        var factory = new TensorFoldTestHttpClientFactory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal))
            {
                discoveryCalls++;
                clock.Advance(TimeSpan.FromMilliseconds(500));
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var enabled = payload.RootElement.TryGetProperty("chat_template_kwargs", out var kwargs)
                    && kwargs.TryGetProperty("enable_thinking", out var value) && value.ValueKind == JsonValueKind.True;
                return TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new
                {
                    harness_tokenizer_version = 1,
                    model = "selected-model",
                    context_length = 8192,
                    count = 1,
                    tokens = new[] { enabled ? 1 : 2 },
                    capabilities = new
                    {
                        thinking_control = new
                        {
                            keyword = "enable_thinking",
                            on_value = true,
                            off_value = false,
                            top_level = false
                        }
                    }
                }));
            }
            clock.Advance(TimeSpan.FromMilliseconds(10));
            return Sse(new ClockedSseStream(clock,
            [
                new(": heartbeat\n\n", 5),
                new(TensorFoldTelemetryTests.Frame(role), 20),
                new(TensorFoldTelemetryTests.Frame(first), 30),
                new(TensorFoldTelemetryTests.Frame(rest), 10),
                new(TensorFoldTelemetryTests.Terminal(100, 10, 40,
                    "{\"prefill_s\":0.05,\"decode_s\":0.02}", tool ? "tool_calls" : "stop"), 20),
                new(TensorFoldTelemetryTests.Done, 0)
            ]));
        });
        var adapter = CreateAdapter(factory, clock, new ThinkingControlDiscovery(factory));
        var provider = TensorFoldContextServiceTests.Provider();
        ValueTask SlowSubscriber()
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return ValueTask.CompletedTask;
        }

        var turn = await adapter.TurnExecutor.ExecuteTurnAsync(provider, new(
            [HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 128,
            ContentDeltaCallback: _ => SlowSubscriber(), ReasoningDeltaCallback: _ => SlowSubscriber(),
            ToolCallStartedCallback: _ => SlowSubscriber()), TestContext.Current.CancellationToken);

        Assert.True(discoveryCalls >= 4);
        Assert.Equal(65, turn.ProviderMetrics!.ClientTimeToFirstTokenMilliseconds);
        Assert.True(clock.ElapsedMilliseconds >= 3000);
        Assert.Null(turn.ProviderMetrics.TimeToFirstTokenMilliseconds);
        Assert.Equal(50, turn.ProviderMetrics.InputProcessingMilliseconds);
        Assert.Equal(20, turn.ProviderMetrics.GenerationMilliseconds);
        Assert.Equal(1200, turn.ProviderMetrics.DerivedInputTokensPerSecond);
        Assert.Equal(500, turn.ProviderMetrics.DerivedOutputTokensPerSecond);
    }

    [Fact]
    public async Task ZeroTimestampAndZeroFirstOutputElapsedAreValidAndObservedOnlyOnce()
    {
        var clock = new TelemetryTestClock();
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(Sse(
            new ClockedSseStream(clock,
            [
                new(TensorFoldTelemetryTests.Frame("{\"role\":\"assistant\"}"), 0),
                new(TensorFoldTelemetryTests.Frame("{\"content\":\"a\"}"), 0),
                new(TensorFoldTelemetryTests.Frame("{\"content\":\"b\"}"), 0),
                new(TensorFoldTelemetryTests.Terminal(2, 2, 0, null), 0),
                new(TensorFoldTelemetryTests.Done, 0)
            ]))));
        var provider = TensorFoldContextServiceTests.Provider()
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        var turn = await CreateAdapter(factory, clock).TurnExecutor.ExecuteTurnAsync(provider, new(
            [HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 16,
            ContentDeltaCallback: _ => { clock.Advance(TimeSpan.FromSeconds(1)); return ValueTask.CompletedTask; }),
            TestContext.Current.CancellationToken);

        Assert.Equal(0, turn.ProviderMetrics!.ClientTimeToFirstTokenMilliseconds);
        Assert.Equal(2, clock.TimestampReads);
        Assert.Equal(2000, clock.ElapsedMilliseconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingDoneOrCancellationAfterTerminalDoesNotExposeCompletedTelemetry(bool cancel)
    {
        var clock = new TelemetryTestClock();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var frames = new List<TimedSseFrame>
        {
            new(TensorFoldTelemetryTests.Frame("{\"content\":\"partial\"}"), 10),
            new(TensorFoldTelemetryTests.Terminal(100, 10, 40,
                "{\"prefill_s\":0.05,\"decode_s\":0.02}"), 10)
        };
        if (cancel) frames.Add(new(TensorFoldTelemetryTests.Done, 0));
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(Sse(
            new ClockedSseStream(clock, frames.ToArray(), beforeRead: index =>
            {
                if (cancel && index == 2) cancellation.Cancel();
            }))));
        var adapter = CreateAdapter(factory, clock);
        var provider = TensorFoldContextServiceTests.Provider()
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        Task<HarnessTurnResult> Invoke() => adapter.TurnExecutor.ExecuteTurnAsync(provider,
            new([HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 16), cancellation.Token);

        Exception failure = cancel
            ? await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamCanceledException>(Invoke)
            : await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(Invoke);
        Assert.False(failure is IHarnessCompletionLimitFailure);
        Assert.Equal("partial", ((IHarnessProviderStreamFailure)failure).PartialTurn.Content);
    }

    [Fact]
    public async Task LengthFailureRetainsClientObservationAndNativeMetrics()
    {
        var clock = new TelemetryTestClock();
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(Sse(
            new ClockedSseStream(clock,
            [
                new(TensorFoldTelemetryTests.Frame("{\"content\":\"partial\"}"), 10),
                new(TensorFoldTelemetryTests.Terminal(100, 10, 40,
                    "{\"prefill_s\":0.05,\"decode_s\":0.02}", "length"), 20),
                new(TensorFoldTelemetryTests.Done, 0)
            ]))));
        var provider = TensorFoldContextServiceTests.Provider()
            with
        { ConfigurationJson = ThinkingTestConfiguration.Boolean };

        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
            CreateAdapter(factory, clock).TurnExecutor.ExecuteTurnAsync(provider,
                new([HarnessMessage.User("hello")], provider.Model, MaxCompletionTokens: 16),
                TestContext.Current.CancellationToken));

        Assert.Equal(10, failure.ProviderMetrics!.ClientTimeToFirstTokenMilliseconds);
        Assert.Equal(50, failure.ProviderMetrics.InputProcessingMilliseconds);
        Assert.Equal(500, failure.ProviderMetrics.DerivedOutputTokensPerSecond);
    }

    [Fact]
    public async Task OtherProviderLengthFailurePreservesNativeMetricsWithoutClientOrDerivedFields()
    {
        var clock = new TelemetryTestClock();
        var text = TensorFoldTelemetryTests.Frame("{\"content\":\"partial\"}")
            + TensorFoldTelemetryTests.Frame("{}", "\"length\"")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":10,\"total_tokens\":110},\"timings\":{\"cache_n\":40,\"prompt_n\":60,\"predicted_n\":10,\"prompt_ms\":50,\"predicted_ms\":20,\"prompt_per_second\":123,\"predicted_per_second\":456}}\n\n"
            + TensorFoldTelemetryTests.Done;
        var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(TensorFoldTestHttpClientFactory.Sse(text)));
        var transport = new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata(), timeProvider: clock);
        var provider = TensorFoldContextServiceTests.Provider("http://provider.invalid/prefix/")
            with
        { Type = ProviderTypes.LlamaCpp, ConfigurationJson = ThinkingTestConfiguration.Boolean };

        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
            transport.CompleteStreamingWithToolsAsync(provider, "llama.cpp", [HarnessMessage.User("hello")],
                16, "auto", [], _ => ValueTask.CompletedTask, _ => ValueTask.CompletedTask,
                _ => ValueTask.CompletedTask, _ => { }, TestContext.Current.CancellationToken,
                OpenAiChatTelemetryDialect.LlamaCpp));

        Assert.Equal(456, failure.ProviderMetrics!.OutputTokensPerSecond);
        Assert.Equal(123, failure.ProviderMetrics.InputTokensPerSecond);
        Assert.Null(failure.ProviderMetrics.ClientTimeToFirstTokenMilliseconds);
        Assert.Null(failure.ProviderMetrics.DerivedInputTokensPerSecond);
        Assert.Null(failure.ProviderMetrics.DerivedOutputTokensPerSecond);
        Assert.Equal(0, clock.TimestampReads);
    }

    private static TensorFoldProviderAdapter CreateAdapter(
        IHttpClientFactory factory, TimeProvider clock, ThinkingControlDiscovery? discovery = null)
    {
        discovery ??= ThinkingTestConfiguration.UnavailableMetadata();
        return new(TensorFoldContextServiceTests.CreateService(factory, discovery), new(factory),
            new(factory, discovery, timeProvider: clock), new(factory), new(factory));
    }

    private static HttpResponseMessage Sse(Stream stream) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(stream)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") }
        }
    };
}

internal sealed class TelemetryTestClock : TimeProvider
{
    private long ticks;
    internal int TimestampReads { get; private set; }
    internal double ElapsedMilliseconds => TimeSpan.FromTicks(ticks).TotalMilliseconds;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { TimestampReads++; return ticks; }
    internal void Advance(TimeSpan elapsed) => ticks = checked(ticks + elapsed.Ticks);
}

internal sealed record TimedSseFrame(string Text, int DelayMilliseconds);

internal sealed class ClockedSseStream(TelemetryTestClock clock, TimedSseFrame[] frames,
    Action<int>? beforeRead = null) : Stream
{
    private int index;
    private byte[]? current;
    private int position;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (current is null)
        {
            beforeRead?.Invoke(index);
            cancellationToken.ThrowIfCancellationRequested();
            if (index == frames.Length) return ValueTask.FromResult(0);
            clock.Advance(TimeSpan.FromMilliseconds(frames[index].DelayMilliseconds));
            current = Encoding.UTF8.GetBytes(frames[index++].Text);
            position = 0;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var count = Math.Min(buffer.Length, current.Length - position);
        current.AsMemory(position, count).CopyTo(buffer);
        position += count;
        if (position == current.Length) current = null;
        return ValueTask.FromResult(count);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
