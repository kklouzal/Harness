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

    [Fact]
    public async Task TheBlockIsReadUnderTheServersNewName()
    {
        var turn = await Parse((Frame("{\"content\":\"answer\"}")
            + Terminal(100, 10, 40, "{\"prefill_s\":0.05,\"decode_s\":0.02,\"decode_tps\":123}") + Done)
            .Replace("\"tensorfold\"", "\"providerone\"", StringComparison.Ordinal));

        Assert.Equal(50, turn.ProviderMetrics!.InputProcessingMilliseconds);
        Assert.Equal(20, turn.ProviderMetrics.GenerationMilliseconds);
        Assert.Equal(123, turn.ProviderMetrics.OutputTokensPerSecond);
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

    // Stats v2 (r2 E3): arrival-based TTFT, queue wait and request preparation.
    // Unknown keys (stats_version, rounds, token_sha) stay ignored.
    [Fact]
    public async Task StatsV2LatencyFieldsMapToNativeMilliseconds()
    {
        var turn = await Parse(Frame("{\"content\":\"answer\"}")
            + Terminal(100, 10, 40, "{\"stats_version\":2,\"prepare_s\":0.25,\"queue_s\":1.5,"
                + "\"ttft_s\":2,\"prefill_s\":0.05,\"decode_s\":0.02,\"decode_tps\":450,"
                + "\"rounds\":3,\"token_sha\":\"abc\"}") + Done);

        var metrics = turn.ProviderMetrics!;
        Assert.Equal(250, metrics.InputPreparationMilliseconds);
        Assert.Equal(1500, metrics.QueueTimeMilliseconds);
        Assert.Equal(2000, metrics.TimeToFirstTokenMilliseconds);
        Assert.Equal(50, metrics.InputProcessingMilliseconds);
        Assert.Equal(20, metrics.GenerationMilliseconds);
        Assert.Equal(450, metrics.OutputTokensPerSecond);
        Assert.Equal(1200, metrics.DerivedInputTokensPerSecond);
        Assert.Null(metrics.MeanInterTokenLatencyMilliseconds);
    }

    [Fact]
    public async Task LatencyOnlyBlockIsRetainedWithoutPhaseDurations()
    {
        var turn = await Parse(Frame("{\"content\":\"answer\"}")
            + Terminal(100, 10, 40, "{\"ttft_s\":0,\"queue_s\":null}") + Done);
        Assert.Equal(0, turn.ProviderMetrics!.TimeToFirstTokenMilliseconds);
        Assert.Null(turn.ProviderMetrics.QueueTimeMilliseconds);
        Assert.Null(turn.ProviderMetrics.InputProcessingMilliseconds);
        Assert.Null(turn.ProviderMetrics.DerivedInputTokensPerSecond);
    }

    // include_usage moves usage to a `choices: []` frame (r2 F3). Production
    // TensorFold attaches its block only to the finish chunk, so durations are
    // kept but rates stay unpaired; stats v2 repeats the block on the usage frame.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparateUsageFramePairsRatesOnlyWhenItCarriesTheBlock(bool usageFrameCarriesBlock)
    {
        const string block = "{\"prefill_s\":0.05,\"decode_s\":0.02,\"ttft_s\":0.3}";
        var turn = await Parse(Frame("{\"content\":\"answer\"}")
            + Frame("{}", "\"stop\"", block)
            + UsageOnly(100, 10, 40, usageFrameCarriesBlock ? block : null) + Done);

        var metrics = turn.ProviderMetrics!;
        Assert.Equal(100, metrics.InputTokens);
        Assert.Equal(40, metrics.CachedInputTokens);
        Assert.Equal(300, metrics.TimeToFirstTokenMilliseconds);
        Assert.Equal(50, metrics.InputProcessingMilliseconds);
        Assert.Equal(usageFrameCarriesBlock ? 1200d : null, metrics.DerivedInputTokensPerSecond);
        Assert.Equal(usageFrameCarriesBlock ? 500d : null, metrics.DerivedOutputTokensPerSecond);
    }

    // r2 E5: opt-in llama.cpp-shaped progress, with the same strict contract
    // (cache <= processed <= total, monotonic, before any generated output).
    [Fact]
    public async Task PromptProgressFollowsTheLlamaCppContract()
    {
        const string progress0 = "{\"total\":100,\"cache\":40,\"processed\":40,\"time_ms\":0}";
        const string progress1 = "{\"total\":100,\"cache\":40,\"processed\":100,\"time_ms\":250}";
        var published = new List<HarnessProviderProgress>();
        var turn = await Parse(Frame("{\"role\":\"assistant\"}") + Progress(progress0) + Progress(progress1)
            + Frame("{\"content\":\"answer\"}") + Terminal(100, 1, 40, null) + Done,
            onProgress: (item, _) => { published.Add(item); return ValueTask.CompletedTask; });

        Assert.Equal("answer", turn.Content);
        Assert.Equal([40L, 100L], published.Select(item => item.ProcessedInputTokens));
        Assert.All(published, item => Assert.Equal(40, item.CachedInputTokens));

        var regression = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            Parse(Progress(progress1) + Progress(progress0)));
        Assert.Contains("regressing prompt progress", regression.Message, StringComparison.Ordinal);
        var afterOutput = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            Parse(Frame("{\"content\":\"started\"}") + Progress(progress1)));
        Assert.Contains("mixed prompt progress", afterOutput.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            Parse(Progress("{\"total\":100,\"cache\":40,\"processed\":0,\"time_ms\":0}")));
    }

    [Theory]
    [InlineData("{\"prefill_s\":1e308}")]
    [InlineData("{\"decode_s\":1e400}")]
    [InlineData("{\"decode_tps\":-1}")]
    [InlineData("{\"decode_tps\":\"NaN\"}")]
    [InlineData("{\"ttft_s\":-0.5}")]
    [InlineData("{\"queue_s\":\"1\"}")]
    [InlineData("{\"prepare_s\":1e308}")]
    [InlineData("{\"ttft_s\":1,\"ttft_s\":2}")]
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

    internal static string UsageOnly(long prompt, long completion, long cache, string? native) =>
        "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":" + prompt + ",\"completion_tokens\":" + completion
        + ",\"total_tokens\":" + checked(prompt + completion) + ",\"prompt_tokens_details\":{\"cached_tokens\":" + cache + "}}"
        + (native is null ? "" : ",\"tensorfold\":" + native) + "}\n\n";

    private static string Progress(string progress) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}],\"prompt_progress\":"
        + progress + "}\n\n";

    private static Task<OpenAiChatStreamParser.ProviderTurn> Parse(string text,
        Func<double>? onFirstOutput = null,
        Func<string, CancellationToken, ValueTask>? onContent = null,
        Func<string, CancellationToken, ValueTask>? onReasoning = null,
        Func<OpenAiChatStreamParser.ProviderToolCallStart, CancellationToken, ValueTask>? onTool = null,
        Func<HarnessProviderProgress, CancellationToken, ValueTask>? onProgress = null) =>
        OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)),
            onContent, onReasoning, TestContext.Current.CancellationToken,
            providerLabel: "TensorFold", onToolCallStarted: onTool, onProviderProgress: onProgress,
            telemetryDialect: OpenAiChatTelemetryDialect.TensorFold, onFirstOutput: onFirstOutput);
}
