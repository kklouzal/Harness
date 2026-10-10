using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class TensorFoldTelemetryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalUsageCountsAndPhaseAveragesStaySeparateFromNativeRates(bool nativeRate)
    {
        var native = nativeRate ? ",\"decode_tps\":123" : "";
        var turn = await Parse(Frame("{\"content\":\"answer\"}")
            + Terminal(100, 10, 40, "{\"prefill_s\":0.05,\"decode_s\":0.02" + native + "}") + Done);

        var metrics = turn.ProviderMetrics!;
        Assert.Equal(100, metrics.InputTokens);
        Assert.Equal(40, metrics.CachedInputTokens);
        Assert.Equal(10, metrics.OutputTokens);
        Assert.Equal(50, metrics.InputProcessingMilliseconds);
        Assert.Equal(20, metrics.GenerationMilliseconds);
        Assert.Equal(1200, metrics.DerivedInputTokensPerSecond);
        Assert.Equal(500, metrics.DerivedOutputTokensPerSecond);
        Assert.Equal(nativeRate ? 123d : null, metrics.OutputTokensPerSecond);
        Assert.Null(metrics.InputTokensPerSecond);
        Assert.Null(metrics.ClientTimeToFirstTokenMilliseconds);
    }

    [Theory]
    [InlineData(null, null, false, false)]
    [InlineData(0d, 0d, false, false)]
    [InlineData(0.05, null, true, false)]
    [InlineData(null, 0.02, false, true)]
    public async Task MissingAndZeroPhaseTimesDoNotProduceRates(
        double? prefill, double? decode, bool inputKnown, bool outputKnown)
    {
        var timings = JsonSerializer.Serialize(new { prefill_s = prefill, decode_s = decode });
        var turn = await Parse(Frame("{\"content\":\"answer\"}")
            + Terminal(100, 10, 40, timings) + Done);

        Assert.Equal(inputKnown ? 1200d : null, turn.ProviderMetrics!.DerivedInputTokensPerSecond);
        Assert.Equal(outputKnown ? 500d : null, turn.ProviderMetrics.DerivedOutputTokensPerSecond);
        Assert.Equal(100, turn.ProviderMetrics.InputTokens);
    }

    [Fact]
    public async Task MissingCacheCountDoesNotAssumeUncachedInput()
    {
        var turn = await Parse(Frame("{\"content\":\"answer\"}")
            + Terminal(100, 10, null, "{\"prefill_s\":0.05,\"decode_s\":0.02}") + Done);
        Assert.Null(turn.ProviderMetrics!.CachedInputTokens);
        Assert.Null(turn.ProviderMetrics.DerivedInputTokensPerSecond);
        Assert.Equal(500, turn.ProviderMetrics.DerivedOutputTokensPerSecond);
    }

    [Fact]
    public async Task EarlierNativeTimingFrameIsPreservedWithoutPairingItToLaterUsage()
    {
        var turn = await Parse(Frame("{\"content\":\"answer\"}", native: "{\"prefill_s\":0.05,\"decode_s\":0.02}")
            + Terminal(100, 10, 40, null) + Done);
        Assert.Equal(50, turn.ProviderMetrics!.InputProcessingMilliseconds);
        Assert.Equal(20, turn.ProviderMetrics.GenerationMilliseconds);
        Assert.Equal(100, turn.ProviderMetrics.InputTokens);
        Assert.Null(turn.ProviderMetrics.DerivedInputTokensPerSecond);
        Assert.Null(turn.ProviderMetrics.DerivedOutputTokensPerSecond);
    }

    [Fact]
    public async Task DerivedOverflowLeavesNativeCountsAndDurationsAvailable()
    {
        var turn = await Parse(Frame("{\"content\":\"answer\"}")
            + Terminal(100, 10, 40, "{\"prefill_s\":5e-324,\"decode_s\":5e-324}") + Done);
        Assert.Equal(100, turn.ProviderMetrics!.InputTokens);
        Assert.True(turn.ProviderMetrics.InputProcessingMilliseconds > 0);
        Assert.True(turn.ProviderMetrics.GenerationMilliseconds > 0);
        Assert.Null(turn.ProviderMetrics.DerivedInputTokensPerSecond);
        Assert.Null(turn.ProviderMetrics.DerivedOutputTokensPerSecond);
    }

    [Theory]
    [InlineData("{\"prefill_s\":1e308}")]
    [InlineData("{\"decode_s\":1e400}")]
    [InlineData("{\"decode_tps\":-1}")]
    [InlineData("{\"decode_tps\":\"NaN\"}")]
    public async Task InvalidNativeMetricNumbersFailWithoutSuccessfulMetrics(string native)
    {
        await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            Parse(Frame("{\"content\":\"answer\"}") + Terminal(100, 10, 40, native) + Done));
    }

    [Fact]
    public async Task CountsBeyondTheJsonIntegerContractAreRejected()
    {
        await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() => Parse(
            Frame("{\"content\":\"answer\"}")
            + Terminal(ProviderTelemetryContract.MaxJsonSafeInteger + 1, 1, 0, null) + Done));
    }

    [Fact]
    public async Task CompletedLengthFailureRetainsSameCallCountsTimingsAndDerivedRates()
    {
        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() => Parse(
            Frame("{\"content\":\"partial\"}")
            + Terminal(100, 10, 40, "{\"prefill_s\":0.05,\"decode_s\":0.02}", "length") + Done));
        Assert.Equal("partial", failure.PartialTurn.Content);
        Assert.Equal(1200, ((IHarnessCompletionLimitFailure)failure).ProviderMetrics!.DerivedInputTokensPerSecond);
        Assert.Equal(500, failure.ProviderMetrics!.DerivedOutputTokensPerSecond);
        Assert.Equal(10, failure.ProviderMetrics.OutputTokens);
        Assert.Null(failure.ProviderMetrics.ClientTimeToFirstTokenMilliseconds);
    }

    [Theory]
    [InlineData("{\"content\":\"answer\"}", "stop")]
    [InlineData("{\"reasoning_content\":\"thought\"}", "stop")]
    [InlineData("{\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{}\"}}]}", "tool_calls")]
    public async Task ObserverRunsOnceBeforeOutputSubscriberCallbacks(string output, string finish)
    {
        var observations = 0;
        var observedBeforeCallbacks = true;
        ValueTask Subscriber()
        {
            observedBeforeCallbacks &= observations == 1;
            return ValueTask.CompletedTask;
        }
        var turn = await Parse(Frame("{\"role\":\"assistant\"}") + Frame(output)
            + Terminal(100, 10, 40, null, finish) + Done,
            onFirstOutput: () => { observations++; return 0; },
            onContent: (_, _) => Subscriber(), onReasoning: (_, _) => Subscriber(),
            onTool: (_, _) => Subscriber());
        Assert.Equal(1, observations);
        Assert.True(observedBeforeCallbacks);
        Assert.Equal(0, turn.ProviderMetrics!.ClientTimeToFirstTokenMilliseconds);
    }

    [Fact]
    public async Task RoleIdsEmptyFragmentsAndControlFramesDoNotObserveOutput()
    {
        var observations = 0;
        var first = Frame("{\"role\":\"assistant\",\"content\":\"\",\"reasoning\":null}");
        var turn = await Parse(": heartbeat\n\n" + first + Terminal(100, 0, 0, null) + Done,
            onFirstOutput: () => { observations++; return 0; });
        Assert.Equal(0, observations);
        Assert.Null(turn.ProviderMetrics!.ClientTimeToFirstTokenMilliseconds);
    }

    [Theory]
    [InlineData("{\"content\":\"\\uD800\"}")]
    [InlineData("{\"content\":42}")]
    [InlineData("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":{}}}]}")]
    public async Task MalformedFragmentsAreRejectedBeforeObserver(string delta)
    {
        var observations = 0;
        await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            Parse(Frame(delta) + Terminal(100, 1, 0, null) + Done,
                onFirstOutput: () => { observations++; return 1; }));
        Assert.Equal(0, observations);
    }

    [Fact]
    public async Task OversizedToolArgumentsAreObservedOnceWithoutRetainingThem()
    {
        var delta = JsonSerializer.Serialize(new
        {
            tool_calls = new[] { new { index = 0, id = "big", type = "function",
            function = new { name = "exec", arguments = new string('x', HarnessProviderLimits.MaxToolArgumentsBytes + 1) } } }
        });
        var observations = 0;
        var turn = await Parse(Frame(delta) + Terminal(100, 1, 0, null, "tool_calls") + Done,
            onFirstOutput: () => { observations++; return 1; });
        Assert.Equal(1, observations);
        var call = Assert.Single(turn.ToolCalls);
        Assert.Equal(HarnessProviderLimits.MaxToolArgumentsBytes + 1, call.OversizedArgumentBytes);
        Assert.DoesNotContain("xxxx", call.ArgumentsJson, StringComparison.Ordinal);
    }

    internal const string Done = "data: [DONE]\n\n";

    internal static string Frame(string delta, string finish = "null", string? native = null) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":" + finish + "}]"
        + (native is null ? "" : ",\"tensorfold\":" + native) + "}\n\n";

    internal static string Terminal(long prompt, long completion, long? cache, string? native, string finish = "stop") =>
        "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"" + finish + "\"}],\"usage\":{\"prompt_tokens\":"
        + prompt + ",\"completion_tokens\":" + completion + ",\"total_tokens\":" + checked(prompt + completion)
        + (cache is null ? "" : ",\"prompt_tokens_details\":{\"cached_tokens\":" + cache + "}") + "}"
        + (native is null ? "" : ",\"tensorfold\":" + native) + "}\n\n";

    private static Task<OpenAiChatStreamParser.ProviderTurn> Parse(string text,
        Func<double>? onFirstOutput = null,
        Func<string, CancellationToken, ValueTask>? onContent = null,
        Func<string, CancellationToken, ValueTask>? onReasoning = null,
        Func<OpenAiChatStreamParser.ProviderToolCallStart, CancellationToken, ValueTask>? onTool = null) =>
        OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)),
            onContent, onReasoning, TestContext.Current.CancellationToken,
            providerLabel: "TensorFold", onToolCallStarted: onTool,
            telemetryDialect: OpenAiChatTelemetryDialect.TensorFold, onFirstOutput: onFirstOutput);
}
