using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Usage statistics contracts that need no database (docs/usage.md): which rate a call is charted by, the cache counts and
// timings a non-streaming reply carries, and the report query's bounds.
public sealed class ProviderCallLedgerTests
{
    private static (double?, double?, double?) R(double? prefill, double? decode, double? firstToken) => (prefill, decode, firstToken);

    [Fact]
    public void RatesPreferTheProvidersOwnAndCountOnlyUncachedPrefill()
    {
        // llama.cpp reports both phase rates itself.
        Assert.Equal(R(900, 40, null), ProviderCallContract.Rates(new(1_000, 10, 100, null),
            new HarnessProviderMetrics(InputTokensPerSecond: 900, OutputTokensPerSecond: 40, InputProcessingMilliseconds: 1)));
        // Phase averages: 400 uncached input tokens over 0.5 s, 30 output tokens over 1.5 s.
        Assert.Equal(R(800, 20, 250), ProviderCallContract.Rates(new(1_000, 30, 500, 100),
            new HarnessProviderMetrics(InputProcessingMilliseconds: 500, GenerationMilliseconds: 1_500, TimeToFirstTokenMilliseconds: 250)));
        // A fully cached prompt has no prefill rate; no output has no decode rate; the client's first token stands in.
        Assert.Equal(R(null, null, 75), ProviderCallContract.Rates(new(1_000, 0, 1_000, null),
            new HarnessProviderMetrics(InputProcessingMilliseconds: 5, GenerationMilliseconds: 5, ClientTimeToFirstTokenMilliseconds: 75)));
        // vLLM's overall rate is the last resort for decode.
        Assert.Equal(R(null, 10.5, null), ProviderCallContract.Rates(null, new HarnessProviderMetrics(OverallOutputTokensPerSecond: 10.5)));
        Assert.Equal(R(null, null, null), ProviderCallContract.Rates(new(1, 1, null, null), null));
    }

    [Fact]
    public void PurposesHaveStableCodesAndKinds()
    {
        Assert.Equal(Enum.GetValues<ProviderCallPurpose>().Length, ProviderCallContract.Purposes.Count);
        Assert.Equal(ProviderCallContract.Purposes.Count, ProviderCallContract.Purposes.Values.Select(value => value.Code).Distinct().Count());
        Assert.Equal(["chat", "cron", "side_question", "subagent"],
            ProviderCallContract.Purposes.Values.Where(value => !value.System).Select(value => value.Code).Order());
        Assert.Throws<ArgumentException>(() => ProviderCallAttribution.For(Guid.Empty, ProviderCallPurpose.Chat));
    }

    [Fact]
    public void NonStreamingRepliesCarryCacheCountsAndNativeTimings()
    {
        using var tensorFold = JsonDocument.Parse("""
            {"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}],
             "usage":{"prompt_tokens":1000,"completion_tokens":21,"total_tokens":1021,"prompt_tokens_details":{"cached_tokens":600}},
             "tensorfold":{"stats_version":2,"prefill_s":0.5,"decode_s":1.0,"decode_tps":20,"ttft_s":0.6,"queue_s":0.05,"prepare_s":0.01}}
            """);
        var completion = OpenAiNonStreamingCompletionParser.Parse(tensorFold.RootElement, "TensorFold",
            telemetryDialect: OpenAiChatTelemetryDialect.TensorFold);
        Assert.Equal(new HarnessTextUsage(1000, 21, 1021, 600), completion.Usage);
        Assert.Equal(600d, completion.ProviderMetrics!.TimeToFirstTokenMilliseconds);
        Assert.Equal(800d, completion.ProviderMetrics.DerivedInputTokensPerSecond);
        Assert.Equal(20d, completion.ProviderMetrics.OutputTokensPerSecond);

        using var llamaCpp = JsonDocument.Parse("""
            {"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}],
             "usage":{"prompt_tokens":50,"completion_tokens":5,"total_tokens":55},
             "timings":{"cache_n":40,"prompt_n":10,"prompt_ms":20,"prompt_per_second":500,"predicted_n":5,"predicted_ms":100,"predicted_per_second":50}}
            """);
        completion = OpenAiNonStreamingCompletionParser.Parse(llamaCpp.RootElement, "llama.cpp",
            telemetryDialect: OpenAiChatTelemetryDialect.LlamaCpp);
        Assert.Equal(40L, completion.Usage!.CachedPromptTokens);
        Assert.Equal(500d, completion.ProviderMetrics!.InputTokensPerSecond);

        // vLLM's cache-write count reaches the call's usage, as from a stream: it has its own price (docs/usage.md).
        using var vllm = JsonDocument.Parse("""
            {"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}],
             "usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15,"prompt_tokens_details":{"cached_tokens":7,"created_cache_tokens":5}}}
            """);
        completion = OpenAiNonStreamingCompletionParser.Parse(vllm.RootElement, "vLLM", telemetryDialect: OpenAiChatTelemetryDialect.Vllm);
        Assert.Equal(new ProviderCallTokens(12, 3, 7, 5), ProviderCallTokens.From(completion.Usage));

        // A standard reply keeps its usage details and has no timings; a malformed timing block is refused as in a stream.
        completion = OpenAiNonStreamingCompletionParser.Parse(llamaCpp.RootElement, "provider");
        Assert.Null(completion.Usage!.CachedPromptTokens);
        Assert.Null(completion.ProviderMetrics);
        using var invalid = JsonDocument.Parse("""
            {"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}],
             "usage":{"prompt_tokens":5,"completion_tokens":1,"total_tokens":6},"timings":{"cache_n":-1}}
            """);
        Assert.ThrowsAny<ProviderProtocolException>(() => OpenAiNonStreamingCompletionParser.Parse(invalid.RootElement, "llama.cpp",
            telemetryDialect: OpenAiChatTelemetryDialect.LlamaCpp));
    }

    [Theory]
    [InlineData("2026-12-01T00:00:00Z", "2026-12-08T00:00:00Z", "hour", "UTC", true)]
    [InlineData("2026-12-01T00:00:00Z", "2026-12-08T00:00:01Z", "hour", "UTC", false)]
    [InlineData("2026-01-01T00:00:00Z", "2027-02-01T00:00:00Z", "week", "UTC", true)]
    [InlineData("2026-01-01T00:00:00Z", "2027-02-06T00:00:00Z", "week", "UTC", false)]
    [InlineData("2026-12-02T00:00:00Z", "2026-12-01T00:00:00Z", "day", "UTC", false)]
    [InlineData("2026-12-01T00:00:00Z", "2026-12-02T00:00:00Z", "month", "UTC", false)]
    [InlineData("2026-12-01T00:00:00Z", "2026-12-02T00:00:00Z", "day", "America/Chicago", true)]
    [InlineData("2026-12-01T00:00:00Z", "2026-12-02T00:00:00Z", "day", "America/Chicago'; --", false)]
    [InlineData("yesterday", "2026-12-02T00:00:00Z", "day", "UTC", false)]
    public void ReportQueriesAreBounded(string from, string to, string bucket, string timeZone, bool accepted)
    {
        var query = UsageReportEndpoints.ParseQuery(from, to, bucket, timeZone, requireBucket: true, out var error);
        Assert.Equal(accepted, query is not null);
        Assert.Equal(accepted, error is null);
    }
}
