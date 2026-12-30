using System.Net;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// Pure policy contracts of the deferred-tool run loop: which provider failures
// are retried and how long Harness waits, how an output-limit cut is answered,
// and the step-limit notice. The integrated loop is covered by the PostgreSQL
// RunWorker tests.
public sealed class RunLoopPolicyTests
{
    private static readonly Guid Run = Guid.Parse("8e0a7f2c-3d1b-4c55-9a6e-0b7d2f4c1a93");

    public static TheoryData<Exception, bool, string?> Failures => new()
    {
        { new ProviderHttpStatusException("HTTP 429", 429, TimeSpan.FromSeconds(3)), false, "RateLimited" },
        { new ProviderHttpStatusException("HTTP 503", 503, null), false, "ServerError" },
        { new ProviderHttpStatusException("HTTP 500", 500, null), false, "ServerError" },
        { new ProviderHttpStatusException("HTTP 400", 400, null), false, null },
        { new ProviderHttpStatusException("HTTP 401", 401, null), false, null },
        { new ProviderHttpStatusException("HTTP 404", 404, null), false, null },
        { new ProviderHttpStatusException("HTTP 413", 413, null), false, null },
        { new ProviderUnavailableException("unavailable", new HttpRequestException("refused")), false, "Connection" },
        { new OpenAiChatStreamParser.ProviderStreamUnavailableException("disconnected",
            new OpenAiChatStreamParser.PartialProviderTurn(null, null), new IOException("reset")), false, "Connection" },
        { new OperationCanceledException(), true, "Timeout" },
        { new OperationCanceledException(), false, null },
        { new ProviderUnavailableException("timeout", new TimeoutException()), false, "Timeout" },
        { new ProviderUnavailableException("plain"), false, null },
        { new ProviderContextUnavailableException("context too large"), false, null },
        { new ProviderProtocolException("bad envelope"), false, null },
        { new OpenAiChatStreamParser.ProviderStreamErrorException("provider error event",
            new OpenAiChatStreamParser.PartialProviderTurn(null, null)), false, null },
        { new OpenAiChatStreamParser.ProviderCompletionLimitException(
            "llama.cpp", new OpenAiChatStreamParser.PartialProviderTurn(null, null), null), false, null },
        { new InvalidOperationException("schema"), false, null },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void OnlyConnectionTimeout5xxAnd429FailuresAreTransient(
        Exception exception, bool deadlineExpired, string? expected) =>
        Assert.Equal(expected, ProviderTransientRetry.Classify(exception, deadlineExpired)?.Kind.ToString());

    [Fact]
    public void RetriesAreBoundedAndTimeoutsRetryOnce()
    {
        var server = new ProviderTransientRetry.Failure(ProviderTransientRetry.FailureKind.ServerError, 503, null);
        for (var previous = 0; previous < ProviderTransientRetry.MaxRetries; previous++)
            Assert.Equal(previous + 1, ProviderTransientRetry.Decide(server, previous, 0, Run, 3)!.Attempt);
        Assert.Null(ProviderTransientRetry.Decide(server, ProviderTransientRetry.MaxRetries, 0, Run, 3));

        var timeout = new ProviderTransientRetry.Failure(ProviderTransientRetry.FailureKind.Timeout, null, null);
        Assert.NotNull(ProviderTransientRetry.Decide(timeout, 0, 0, Run, 3));
        Assert.Null(ProviderTransientRetry.Decide(timeout, 1, ProviderTransientRetry.MaxTimeoutRetries, Run, 3));
        // An earlier timeout does not use up a later server-error retry.
        Assert.NotNull(ProviderTransientRetry.Decide(server, 1, 1, Run, 3));
    }

    [Fact]
    public void RetryAfterIsHonouredUpToItsCapAndNeverShortened()
    {
        var shortHint = new ProviderTransientRetry.Failure(ProviderTransientRetry.FailureKind.RateLimited, 429, TimeSpan.FromSeconds(45));
        Assert.Equal(TimeSpan.FromSeconds(45), ProviderTransientRetry.Decide(shortHint, 0, 0, Run, 3)!.Delay);
        var atCap = shortHint with { RetryAfter = ProviderTransientRetry.MaxRetryAfter };
        Assert.Equal(ProviderTransientRetry.MaxRetryAfter, ProviderTransientRetry.Decide(atCap, 0, 0, Run, 3)!.Delay);
        // A hint below the computed backoff does not shorten it.
        var tiny = shortHint with { RetryAfter = TimeSpan.Zero };
        Assert.Equal(ProviderTransientRetry.Backoff(Run, 3, 1), ProviderTransientRetry.Decide(tiny, 0, 0, Run, 3)!.Delay);
        // Beyond the cap Harness stops rather than retrying earlier than asked.
        var beyond = shortHint with { RetryAfter = ProviderTransientRetry.MaxRetryAfter + TimeSpan.FromSeconds(1) };
        Assert.Null(ProviderTransientRetry.Decide(beyond, 0, 0, Run, 3));
        Assert.Equal("Provider returned HTTP 429 (TooManyRequests); the provider asked to retry after 61 s, beyond Harness's 60 s retry limit, so it was not retried.",
            ProviderTransientRetry.ExhaustedMessage("Provider returned HTTP 429 (TooManyRequests).", beyond, 0));
        Assert.Equal("Provider returned HTTP 503 (ServiceUnavailable) (after 4 attempts).",
            ProviderTransientRetry.ExhaustedMessage("Provider returned HTTP 503 (ServiceUnavailable).",
                beyond with { RetryAfter = null }, 3));
    }

    [Fact]
    public void BackoffIsExponentialWithReproducibleEqualJitterBelowItsCeiling()
    {
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            var ceiling = TimeSpan.FromTicks(Math.Min(ProviderTransientRetry.BaseDelay.Ticks << (attempt - 1),
                ProviderTransientRetry.MaxBackoff.Ticks));
            var delays = Enumerable.Range(0, 64).Select(position => ProviderTransientRetry.Backoff(Run, position, attempt)).ToArray();
            Assert.All(delays, delay => Assert.InRange(delay, ceiling / 2, ceiling));
            Assert.All(delays, delay => Assert.Equal(0, delay.Ticks % TimeSpan.TicksPerMillisecond));
            Assert.True(delays.Distinct().Count() > 32, "jitter spreads retries across runs and positions");
            Assert.Equal(delays, Enumerable.Range(0, 64).Select(position => ProviderTransientRetry.Backoff(Run, position, attempt)));
        }
        // These fixed runs occupy different millisecond buckets. Random runs can legitimately collide.
        var otherRun = Guid.Parse("8e0a7f2c-3d1b-4c55-9a6e-0b7d2f4c1a94");
        Assert.NotEqual(ProviderTransientRetry.Backoff(Run, 3, 2), ProviderTransientRetry.Backoff(otherRun, 3, 2));
    }

    [Fact]
    public async Task StreamingHttpRefusalCarriesItsStatusAndRetryAfter()
    {
        var now = DateTimeOffset.Parse("2026-10-26T12:00:00Z");
        foreach (var (configure, status, expected) in new (Action<HttpResponseMessage>, HttpStatusCode, TimeSpan?)[]
        {
            (response => response.Headers.RetryAfter = new(TimeSpan.FromSeconds(7)), HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(7)),
            (response => response.Headers.RetryAfter = new(now.AddSeconds(30)), HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(30)),
            (response => response.Headers.RetryAfter = new(now.AddSeconds(-30)), HttpStatusCode.ServiceUnavailable, TimeSpan.Zero),
            (_ => { }, HttpStatusCode.BadGateway, null),
            (_ => { }, HttpStatusCode.BadRequest, null),
        })
        {
            using var client = new HttpClient(new Handler(() =>
            {
                var response = new HttpResponseMessage(status);
                configure(response);
                return response;
            }));
            var transport = new OpenAiChatTransport(new ClientFactory(client), ThinkingTestConfiguration.UnavailableMetadata(),
                new FixedClock(now));
            var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
                new Uri("http://stub/"), "model", TimeSpan.FromSeconds(30), true, 0);
            var failure = await Assert.ThrowsAsync<ProviderHttpStatusException>(() => transport.CompleteStreamingWithToolsAsync(
                provider, "llama.cpp", [HarnessMessage.Instruction("System."), HarnessMessage.User("Hi")], 16, "auto", [],
                _ => ValueTask.CompletedTask, _ => ValueTask.CompletedTask, _ => ValueTask.CompletedTask, _ => { },
                TestContext.Current.CancellationToken));
            Assert.Equal((int)status, failure.StatusCode);
            Assert.Equal(expected, failure.RetryAfter);
            Assert.Equal($"llama.cpp returned HTTP {(int)status} ({status}).", failure.Message);
        }
    }

    [Fact]
    public void ACutCallIsAnsweredWithTheCentralCutOffFormEvenWhenItsJsonLooksComplete()
    {
        var complete = new HarnessToolCall("c1", ExecTool.Name, "{\"command\":\"ls\"}") { CutByOutputLimit = true };
        var admission = RunWorker.AdmitToolCall(complete, "llama.cpp", HarnessToolCatalog.All);
        Assert.Equal(
            "llama.cpp reached its output limit (finish_reason length) after 16 bytes of arguments for 'exec', so the call " +
            "was cut off and no tool ran. Resend it as one complete call, splitting long content across smaller calls.",
            admission.Error);
        // The received prefix is kept as the recorded call, never normalized into another.
        Assert.Equal((ExecTool.Name, "{\"command\":\"ls\"}"), (admission.ExecutedName, admission.ExecutedArgumentsJson));
        Assert.Null(admission.Correction);
        var oversized = new HarnessToolCall("c2", FileTools.CreateName, HarnessToolCall.OversizedArgumentsPlaceholder(70_000))
        { CutByOutputLimit = true, OversizedArgumentBytes = 70_000 };
        Assert.Contains("after 70000 bytes", RunWorker.AdmitToolCall(oversized, "llama.cpp", HarnessToolCatalog.All).Error);
        Assert.Null(RunWorker.AdmitToolCall(complete with { CutByOutputLimit = false }, "llama.cpp", HarnessToolCatalog.All).Error);
    }

    [Fact]
    public void OnlyTextOrCallsCanBeRecoveredFromAnOutputLimitCut()
    {
        HarnessToolCall[] calls = [new("c1", ExecTool.Name, "{") { CutByOutputLimit = true }];
        Assert.True(OutputLimitContinuation.CanRecover(Limit("partial answer", []), 1));
        Assert.False(OutputLimitContinuation.CanRecover(Limit("partial answer", []), OutputLimitContinuation.MaxRecoveriesPerRun));
        // A cut call is a call that could not run; how many of those a run may have is BadToolCalls' rule.
        Assert.True(OutputLimitContinuation.CanRecover(Limit(null, calls), OutputLimitContinuation.MaxRecoveriesPerRun));
        Assert.False(OutputLimitContinuation.CanRecover(Limit(null, []), 0));
        Assert.False(OutputLimitContinuation.CanRecover(Limit("  \n", []), 0));
        Assert.Equal("output_limit_continuation:" + Run.ToString("D"), OutputLimitContinuation.NoticeReceipt(Run));
        Assert.StartsWith("[Harness output limit]\n", OutputLimitContinuation.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void StepLimitNoticeNamesTheLimitAndForbidsToolsWithoutRemovingThem()
    {
        Assert.True(RunStepLimit.IsValid(null));
        Assert.True(RunStepLimit.IsValid(1));
        Assert.True(RunStepLimit.IsValid(10_000));
        Assert.False(RunStepLimit.IsValid(0));
        Assert.False(RunStepLimit.IsValid(10_001));
        Assert.Equal(
            "[Harness step limit]\nThis run may make at most 1 provider call and this reply is the last one. The tools are " +
            "still listed, but no tool call in this reply will run. Reply now with a concise summary of what was done, the " +
            "current status, and the remaining next steps.",
            RunStepLimit.Notice(1));
        Assert.Contains("at most 25 provider calls", RunStepLimit.Notice(25), StringComparison.Ordinal);
        Assert.Equal("step_limit:" + Run.ToString("D"), RunStepLimit.NoticeReceipt(Run));
        Assert.Equal("vLLM reached this agent's step limit of 3 provider calls; its final reply requested `exec`, `file_read`, which did not run. Send a new message to continue.",
            RunStepLimit.ToolCallsFailure("vLLM", 3, [ExecTool.Name, FileTools.ReadName, ExecTool.Name]));
    }

    private static TestLimit Limit(string? content, IReadOnlyList<HarnessToolCall> calls) =>
        new(new HarnessPartialTurn(content, null), calls);

    private sealed record TestLimit(HarnessPartialTurn PartialTurn, IReadOnlyList<HarnessToolCall> CutToolCalls) : IHarnessCompletionLimitFailure
    {
        public HarnessTurnUsage? Usage => null;
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond());
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
