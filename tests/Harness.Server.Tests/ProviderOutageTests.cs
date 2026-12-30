using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

// Pause on provider outage (docs/providers.md#provider-outages): the schedule, the one-tracker-per-provider prober, what
// counts as "down", and the resumed stream's display of an interrupted reply.
public sealed class ProviderOutageTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

    private static ProviderConfig Provider(Guid? id = null, string type = ProviderTypes.LlamaCpp) => new(id ?? Guid.NewGuid(), null,
        "Local llama", type, new Uri("http://llama.invalid/"), "model", TimeSpan.FromSeconds(30), true, 0);

    private static ProviderTransientRetry.Failure Connection => new(ProviderTransientRetry.FailureKind.Connection, null, null);

    [Fact]
    public void ScheduleRetriesAfter30Then60Then90ThenEvery90HonouringRetryAfter()
    {
        Assert.Equal([30, 60, 90, 90, 90, 90], Enumerable.Range(0, 6).Select(attempt => ProviderOutageSchedule.Delay(attempt).TotalSeconds));
        // A provider's Retry-After only ever makes the wait longer, up to an hour.
        Assert.Equal(TimeSpan.FromSeconds(30), ProviderOutageSchedule.Delay(0, TimeSpan.FromSeconds(5)));
        Assert.Equal(TimeSpan.FromSeconds(300), ProviderOutageSchedule.Delay(0, TimeSpan.FromSeconds(300)));
        Assert.Equal(TimeSpan.FromSeconds(120), ProviderOutageSchedule.Delay(4, TimeSpan.FromSeconds(120)));
        Assert.Equal(TimeSpan.FromHours(1), ProviderOutageSchedule.Delay(1, TimeSpan.FromDays(3)));
        // Resumes are spread 250 ms apart, oldest first, at most 5 s.
        Assert.Equal([0, 250, 500], Enumerable.Range(0, 3).Select(rank => ProviderOutageSchedule.ResumeOffset(rank).TotalMilliseconds));
        Assert.Equal(TimeSpan.FromSeconds(5), ProviderOutageSchedule.ResumeOffset(1000));
        Assert.False(ProviderOutageSchedule.Participates(ProviderTypes.Codex));
        Assert.False(ProviderOutageSchedule.Participates(ProviderTypes.ClaudeCode));
        Assert.True(ProviderOutageSchedule.Participates(ProviderTypes.TensorFold));
    }

    [Fact]
    public void ProviderDownIsNarrow()
    {
        static ProviderTransientRetry.Failure? Classify(Exception exception, bool deadline = false) =>
            ProviderTransientRetry.Classify(exception, deadline);
        // Down: connection, DNS, reset, a response that ended early, HTTP 5xx and 429, a timeout with no response.
        Assert.Equal(ProviderTransientRetry.FailureKind.Connection, Classify(new ProviderUnavailableException("x",
            new HttpRequestException(HttpRequestError.ConnectionError, "refused")))!.Kind);
        Assert.Equal(ProviderTransientRetry.FailureKind.Connection, Classify(new ProviderUnavailableException("x",
            new HttpRequestException(HttpRequestError.NameResolutionError, "dns")))!.Kind);
        Assert.Equal(ProviderTransientRetry.FailureKind.Connection, Classify(new OpenAiChatStreamParser.ProviderStreamUnavailableException(
            "disconnected", new("partial", null), new IOException("reset")))!.Kind);
        Assert.Equal(503, Classify(new ProviderHttpStatusException("x", 503, null))!.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(9), Classify(new ProviderHttpStatusException("x", 429, TimeSpan.FromSeconds(9)))!.RetryAfter);
        Assert.Equal(ProviderTransientRetry.FailureKind.Timeout, Classify(new OperationCanceledException(), deadline: true)!.Kind);
        // Pre-turn requests keep their status: counting refused with 502 or 429 is an outage, 400 is not.
        Assert.Equal(502, Classify(new ProviderContextDiagnosticException("count") { StatusCode = HttpStatusCode.BadGateway })!.StatusCode);
        Assert.Equal(ProviderTransientRetry.FailureKind.RateLimited,
            Classify(new ProviderContextDiagnosticException("count") { StatusCode = HttpStatusCode.TooManyRequests })!.Kind);
        Assert.Null(Classify(new ProviderContextDiagnosticException("count") { StatusCode = HttpStatusCode.BadRequest }));
        Assert.Equal(ProviderTransientRetry.FailureKind.Connection, Classify(new ProviderContextDiagnosticException("count",
            new HttpRequestException(HttpRequestError.ConnectionError, "refused")))!.Kind);
        Assert.Equal(503, Classify(new ProviderTransientCompletionException(503))!.StatusCode);
        // Full, not down: a 503 that says when to come back, from any request.
        var soon = TimeSpan.FromSeconds(1);
        foreach (var refused in new Exception[] { new ProviderHttpStatusException("x", 503, soon), new ProviderTransientCompletionException(503, soon),
            new ProviderContextDiagnosticException("count") { StatusCode = HttpStatusCode.ServiceUnavailable, RetryAfter = soon } })
            Assert.Equal(new(ProviderTransientRetry.FailureKind.RateLimited, 503, soon), Classify(refused));
        Assert.Equal(ProviderTransientRetry.FailureKind.ServerError, Classify(new ProviderHttpStatusException("x", 502, soon))!.Kind);
        // Not down: other 4xx, TLS and protocol faults, the provider's own stream error, protocol and context errors.
        foreach (var status in new[] { 400, 401, 403, 404, 413, 422 })
            Assert.Null(Classify(new ProviderHttpStatusException("x", status, null)));
        Assert.Null(Classify(new ProviderUnavailableException("x", new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"))));
        Assert.Null(Classify(new ProviderUnavailableException("x", new HttpRequestException(HttpRequestError.HttpProtocolError, "h2"))));
        // Nor a credential that cannot be used or a redirect to another origin: only an Administrator's edit cures them.
        foreach (var fault in new HttpRequestException[] { new ProviderCredentialUnavailableException("no key"), new ProviderRedirectRefusedException("elsewhere") })
        {
            Assert.Null(Classify(new ProviderUnavailableException("x", fault)));
            Assert.Null(Classify(new ProviderContextDiagnosticException("count", fault)));
            Assert.Null(BackgroundProviderLoadGate.BackgroundOutage(new ProviderUnavailableException("x", fault)));
        }
        Assert.Null(Classify(new OpenAiChatStreamParser.ProviderStreamErrorException("provider error", new("partial", null))));
        Assert.Null(Classify(new ProviderProtocolException("bad frame")));
        Assert.Null(Classify(new ProviderContextUnavailableException("too long")));
        // Background work never treats a timeout as an outage: it waits behind foreground work by design.
        Assert.Null(BackgroundProviderLoadGate.BackgroundOutage(new ProviderUnavailableException("x", new TaskCanceledException())));
        Assert.NotNull(BackgroundProviderLoadGate.BackgroundOutage(new InvalidOperationException("wrapped",
            new ProviderTransientCompletionException(429))));
    }

    // Real sockets, no stubs: a server that dies mid-stream and a port nobody listens on are both "provider down".
    [Fact]
    public async Task ARealDroppedConnectionAndARefusedConnectionClassifyAsDown()
    {
        var token = TestContext.Current.CancellationToken;
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync(token);
            var buffer = new byte[8192];
            await socket.ReceiveAsync(buffer, token);
            const string frame = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Partial\"},\"finish_reason\":null}]}\n\n";
            var head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n"
                + $"{System.Text.Encoding.UTF8.GetByteCount(frame):x}\r\n{frame}\r\n";
            await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(head), token);
            socket.LingerState = new System.Net.Sockets.LingerOption(true, 0);
            socket.Close(); // the provider process dies: no terminal chunk
        }, token);
        using var client = new HttpClient();
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/v1/chat/completions", HttpCompletionOption.ResponseHeadersRead, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var dropped = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamUnavailableException>(() =>
            OpenAiChatStreamParser.ParseAsync(stream, cancellationToken: token));
        await server;
        listener.Stop();
        Assert.Equal("Partial", ((IHarnessProviderStreamFailure)dropped).PartialTurn.Content);
        Assert.Equal(ProviderTransientRetry.FailureKind.Connection, ProviderTransientRetry.Classify(dropped, false)!.Kind);

        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://127.0.0.1:{port}/health", token));
        Assert.Equal(ProviderTransientRetry.FailureKind.Connection,
            ProviderTransientRetry.Classify(new ProviderUnavailableException("chat is unavailable", refused), false)!.Kind);
    }

    [Fact]
    public async Task OneProberPerProviderRunsTheScheduleAndRecoveryWakesListeners()
    {
        var time = new ManualTimeProvider(Start);
        var probe = new ScriptedProbe();
        var store = new RecordingOutageStore();
        await using var tracker = new ProviderOutageTracker(probe, store, NullLogger<ProviderOutageTracker>.Instance, time);
        var listener = new RecordingListener();
        tracker.AddListener(listener);
        var provider = Provider();
        var other = Provider();

        var opened = await tracker.ReportAsync(provider, Guid.NewGuid(), Connection, CancellationToken.None);
        Assert.Equal((Start.UtcDateTime, Start.UtcDateTime.AddSeconds(30), 0, "connection failure"),
            (opened.Since, opened.NextAttemptAt, opened.FailedAttempts, opened.Failure));
        // A second unit on the same provider joins the outage: no second prober, no schedule reset.
        await Eventually(() => time.PendingTimers == 1);
        time.Advance(TimeSpan.FromSeconds(10));
        var joined = await tracker.ReportAsync(provider, Guid.NewGuid(), Connection, CancellationToken.None);
        Assert.Equal(opened, joined);
        // Two providers down at once are tracked independently.
        await tracker.ReportAsync(other, Guid.NewGuid(), new(ProviderTransientRetry.FailureKind.ServerError, 502, null), CancellationToken.None);
        Assert.Equal(2, tracker.Current().Count);

        probe.Next(provider.Id, ProviderProbeResult.Down("health check unavailable"));
        time.Advance(TimeSpan.FromSeconds(19));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(0, probe.Calls(provider.Id));
        time.Advance(TimeSpan.FromSeconds(1));
        await Eventually(() => tracker.Get(provider.Id)!.FailedAttempts == 1);
        Assert.Equal(Start.UtcDateTime.AddSeconds(30 + 60), tracker.Get(provider.Id)!.NextAttemptAt);
        probe.Next(provider.Id, ProviderProbeResult.Down("health check unavailable"));
        await Armed(time, tracker, provider.Id);
        time.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, probe.Calls(provider.Id));
        time.Advance(TimeSpan.FromSeconds(1));
        await Eventually(() => tracker.Get(provider.Id)!.FailedAttempts == 2);
        Assert.Equal(Start.UtcDateTime.AddSeconds(30 + 60 + 90), tracker.Get(provider.Id)!.NextAttemptAt);
        probe.Next(provider.Id, ProviderProbeResult.Down("health check unavailable"));
        await Armed(time, tracker, provider.Id);
        time.Advance(TimeSpan.FromSeconds(90));
        await Eventually(() => tracker.Get(provider.Id)!.FailedAttempts == 3);
        Assert.Equal(Start.UtcDateTime.AddSeconds(30 + 60 + 90 + 90), tracker.Get(provider.Id)!.NextAttemptAt);
        Assert.Equal(3, probe.Calls(provider.Id));

        var live = provider with { BaseUrl = new Uri("http://moved.invalid/") };
        probe.Next(provider.Id, ProviderProbeResult.Up(live));
        await Armed(time, tracker, provider.Id);
        time.Advance(TimeSpan.FromSeconds(90));
        await Eventually(() => listener.Recovered.Count == 1);
        Assert.Equal((provider.Id, live), listener.Recovered[0]);
        Assert.False(tracker.IsDown(provider.Id));
        await Eventually(() => store.Deleted.Contains(provider.Id));
        // The other provider's outage is unaffected and kept its own prober (its attempts fail by default).
        Assert.True(tracker.IsDown(other.Id));
        Assert.True(probe.Calls(other.Id) >= 1);
        Assert.Contains(store.Saved, saved => saved.ProviderId == other.Id && saved.Failure == "HTTP 502");
        // Each transition was told to listeners (opened, still down three times; the other provider's too).
        Assert.Equal(4, listener.Changed.Count(change => change.ProviderId == provider.Id));
    }

    [Fact]
    public async Task RetryAfterOnlyDelaysAndAFailureSoonAfterRecoveryContinuesTheSchedule()
    {
        var time = new ManualTimeProvider(Start);
        var probe = new ScriptedProbe();
        await using var tracker = new ProviderOutageTracker(probe, new RecordingOutageStore(), NullLogger<ProviderOutageTracker>.Instance, time);
        var listener = new RecordingListener();
        tracker.AddListener(listener);
        var provider = Provider();

        var limited = await tracker.ReportAsync(provider, Guid.NewGuid(),
            new(ProviderTransientRetry.FailureKind.RateLimited, 429, TimeSpan.FromSeconds(300)), CancellationToken.None);
        Assert.Equal(Start.UtcDateTime.AddSeconds(300), limited.NextAttemptAt);
        // A later hint that asks for less does not pull the attempt earlier; one that asks for more pushes it.
        await tracker.ReportAsync(provider, Guid.NewGuid(), new(ProviderTransientRetry.FailureKind.RateLimited, 429, TimeSpan.FromSeconds(10)),
            CancellationToken.None);
        Assert.Equal(Start.UtcDateTime.AddSeconds(300), tracker.Get(provider.Id)!.NextAttemptAt);
        await tracker.ReportAsync(provider, Guid.NewGuid(), new(ProviderTransientRetry.FailureKind.RateLimited, 429, TimeSpan.FromSeconds(600)),
            CancellationToken.None);
        Assert.Equal(Start.UtcDateTime.AddSeconds(600), tracker.Get(provider.Id)!.NextAttemptAt);
        await Eventually(() => time.PendingTimers == 1);
        time.Advance(TimeSpan.FromSeconds(300));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(0, probe.Calls(provider.Id));

        probe.Next(provider.Id, ProviderProbeResult.Down("x"));
        await Armed(time, tracker, provider.Id);
        time.Advance(TimeSpan.FromSeconds(300));
        await Eventually(() => tracker.Get(provider.Id)!.FailedAttempts == 1);
        probe.Next(provider.Id, ProviderProbeResult.Up(provider));
        await Armed(time, tracker, provider.Id);
        time.Advance(TimeSpan.FromSeconds(60));
        await Eventually(() => listener.Recovered.Count == 1);

        // A real request fails again a minute later: the same outage, its schedule where it was (one failed attempt: 60 s).
        time.Advance(TimeSpan.FromSeconds(60));
        var again = await tracker.ReportAsync(provider, Guid.NewGuid(), Connection, CancellationToken.None);
        Assert.Equal((Start.UtcDateTime, 1), (again.Since, again.FailedAttempts));
        Assert.Equal(time.GetUtcNow().UtcDateTime.AddSeconds(60), again.NextAttemptAt);
        probe.Next(provider.Id, ProviderProbeResult.Up(provider));
        await Armed(time, tracker, provider.Id);
        time.Advance(TimeSpan.FromSeconds(60));
        await Eventually(() => listener.Recovered.Count == 2);
        // Past the grace window a failure opens a new outage at 30 s.
        time.Advance(ProviderOutageSchedule.RecoveryGrace + TimeSpan.FromSeconds(1));
        var fresh = await tracker.ReportAsync(provider, Guid.NewGuid(), Connection, CancellationToken.None);
        Assert.Equal((time.GetUtcNow().UtcDateTime, 0, time.GetUtcNow().UtcDateTime.AddSeconds(30)),
            (fresh.Since, fresh.FailedAttempts, fresh.NextAttemptAt));
    }

    [Fact]
    public async Task AProviderThatIsRemovedOrEditedIsProbedAtOnceAndAGoneProviderEndsTheOutage()
    {
        var time = new ManualTimeProvider(Start);
        var probe = new ScriptedProbe();
        var store = new RecordingOutageStore();
        await using var tracker = new ProviderOutageTracker(probe, store, NullLogger<ProviderOutageTracker>.Instance, time);
        var listener = new RecordingListener();
        tracker.AddListener(listener);
        var provider = Provider();
        await tracker.ReportAsync(provider, Guid.NewGuid(), Connection, CancellationToken.None);
        probe.Next(provider.Id, ProviderProbeResult.Gone("The provider was disabled or removed while this run waited for it."));
        tracker.ProviderChanged(provider.Id);
        await Eventually(() => listener.Gone.Count == 1);
        Assert.Equal(0, time.Elapsed.Ticks);
        Assert.Equal((provider.Id, "The provider was disabled or removed while this run waited for it."), listener.Gone[0]);
        Assert.False(tracker.IsDown(provider.Id));
        await Eventually(() => store.Deleted.Contains(provider.Id));
        // A restored outage (startup) keeps its recorded schedule.
        var restored = new ProviderOutageSnapshot(provider.Id, provider.Name, Start.UtcDateTime.AddMinutes(-10), Start.UtcDateTime.AddSeconds(45), 5, "HTTP 503");
        tracker.Restore(restored, Guid.NewGuid());
        Assert.Equal(restored, tracker.Get(provider.Id));
        probe.Next(provider.Id, ProviderProbeResult.Up(provider));
        await Eventually(() => time.PendingTimers == 1);
        time.Advance(TimeSpan.FromSeconds(44));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, probe.Calls(provider.Id));
        time.Advance(TimeSpan.FromSeconds(1));
        await Eventually(() => listener.Recovered.Count == 1);
        // Native providers never pause.
        await Assert.ThrowsAsync<ArgumentException>(() => tracker.ReportAsync(Provider(type: ProviderTypes.Codex), Guid.NewGuid(),
            Connection, CancellationToken.None));
    }

    // Thinking-profile discovery reports a provider that is down (no connection, HTTP 5xx or 429) instead of caching an
    // unknown profile, and keeps the degraded profile for any other refusal (401 must not pause a run).
    [Fact]
    public async Task DiscoveryReportsOnlyAProviderThatIsDown()
    {
        async Task<Exception?> ResolveAsync(Func<HttpResponseMessage> respond)
        {
            var discovery = new ThinkingControlDiscovery(new StubFactory(respond));
            try
            {
                await discovery.ResolveProfileAsync(Provider(), TestContext.Current.CancellationToken);
                return null;
            }
            catch (Exception exception) { return exception; }
        }
        Assert.Equal(ProviderTransientRetry.FailureKind.Connection, ProviderTransientRetry.Classify((await ResolveAsync(() =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")))!, false)!.Kind);
        Assert.Equal(503, ProviderTransientRetry.Classify((await ResolveAsync(() =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))!, false)!.StatusCode);
        Assert.Null(await ResolveAsync(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        Assert.Null(await ResolveAsync(() => new HttpResponseMessage(HttpStatusCode.Forbidden)));
        // A configuration fault is reported with its fix, and is not an outage.
        var redirected = (await ResolveAsync(() => throw new ProviderRedirectRefusedException("http://elsewhere.test")))!;
        Assert.Contains("enter that address as the base URL", redirected.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("elsewhere.test", redirected.Message, StringComparison.Ordinal);
        Assert.Null(ProviderTransientRetry.Classify(redirected, false));
    }

    private sealed class StubFactory(Func<HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Stub(respond));
        private sealed class Stub(Func<HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(respond());
        }
    }

    // A reporter cancelled mid-report (Stop during the last retry) or a storage failure never leaves an outage unprobed,
    // and a listener that fails while the outage ends is retried until it succeeds.
    [Fact]
    public async Task AnOutageIsAlwaysProbedAndItsEndIsRetriedUntilListenersSucceed()
    {
        var time = new ManualTimeProvider(Start);
        var probe = new ScriptedProbe();
        await using var tracker = new ProviderOutageTracker(probe, new FailingStore(), NullLogger<ProviderOutageTracker>.Instance, time);
        var listener = new FlakyListener();
        tracker.AddListener(listener);
        var provider = Provider();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await tracker.ReportAsync(provider, Guid.NewGuid(), Connection, cancelled.Token);
        probe.Next(provider.Id, ProviderProbeResult.Up(provider));
        await Eventually(() => time.PendingTimers == 1);
        time.Advance(TimeSpan.FromSeconds(30));
        await Eventually(() => listener.Calls == 1);
        // Forgotten at once: a new failure opens a fresh outage while the first one's end is retried.
        Assert.False(tracker.IsDown(provider.Id));
        await Eventually(() => time.PendingTimers == 1);
        time.Advance(TimeSpan.FromSeconds(30));
        await Eventually(() => listener.Calls == 2);
    }

    private sealed class FailingStore : IProviderOutageStore
    {
        public Task SaveAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken) => throw new TimeoutException("storage");
        public Task DeleteAsync(Guid providerId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FlakyListener : IProviderOutageListener
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        public Task OutageChangedAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ProviderRecoveredAsync(Guid providerId, ProviderConfig live, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == 1 ? throw new TimeoutException("storage") : Task.CompletedTask;
        public Task ProviderGoneAsync(Guid providerId, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void ResumeStateRoundTripsAndRejectsCorruptRecords()
    {
        var state = new RunResumeState
        {
            RunSequence = 7,
            ToolSequence = 3,
            ProviderSteps = 2,
            BadToolCalls = 1,
            OutputLimitRecoveries = 1,
            StepLimitNoticeSent = true,
            RetrySeed = 42,
            Usage = new() { Prompt = 100, Completion = 20, Cached = 5, CacheWriteKnown = false },
            Partial = new() { Content = "Partial", Reasoning = "Thought", ToolCallStarted = false }
        };
        Assert.Equal(state.Serialize(), RunResumeState.Parse(state.Serialize()).Serialize());
        Assert.True(state.Partial.Continuable);
        Assert.False((state.Partial with { ToolCallStarted = true }).Continuable);
        Assert.False(new RunResumePartial { Reasoning = "only reasoning" }.Continuable);
        Assert.Throws<InvalidOperationException>(() => RunResumeState.Parse("{\"v\":2}"));
        Assert.Throws<InvalidOperationException>(() => RunResumeState.Parse("{\"v\":1,\"runSequence\":0}"));
        Assert.Throws<InvalidOperationException>(() => RunResumeState.Parse("{\"v\":1,\"unknown\":1}"));
        Assert.Throws<InvalidOperationException>(() => RunResumeState.Parse("{\"v\":1,\"partial\":{}}"));
        Assert.Throws<InvalidOperationException>(() => RunResumeState.Parse("not json"));
    }

    [Fact]
    public async Task ResumedStreamShowsThePartialThenOnlyWhatARegeneratedTurnAddsAndResetsOnADifferentReply()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var claim = new RunWorker.RunClaim(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
            null, "model", null, TimeSpan.FromSeconds(30));
        Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
        using var subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;
        Assert.True((await subscription.Reader.ReadAsync(TestContext.Current.CancellationToken)).Reset);

        // A deterministic provider regenerates the same reply: the user sees the partial, then only the rest.
        var partial = new RunResumePartial { Content = "Hello wor", Reasoning = "Think." };
        var regenerated = new ResumedTurnStream(partial, continuing: false, broadcaster, claim);
        regenerated.ShowPartial();
        foreach (var delta in new[] { "Thi", "nk." }) regenerated.Reasoning(delta);
        foreach (var delta in new[] { "Hello", " wor", "ld!" }) regenerated.Content(delta);
        var events = await Drain(subscription, 3);
        Assert.Equal([("Think.", true), ("Hello wor", false), ("ld!", false)], events.Select(item => (item.Text!, item.Reasoning)));
        Assert.Equal(new RunResumePartial { Content = "Hello wor", Reasoning = "Think." },
            regenerated.PartialForPause(new("Hello", "Think."), toolCallStarted: false));

        // A reply that differs resets the stream and shows the regenerated text instead.
        var other = new ResumedTurnStream(new RunResumePartial { Content = "Hello wor" }, continuing: false, broadcaster, claim);
        other.ShowPartial();
        Assert.Equal("Hello wor", Assert.Single(await Drain(subscription, 1)).Text);
        // (A reset discards what a subscriber has not read yet, so the shown partial is read first.)
        other.Content("Goodbye");
        events = await Drain(subscription, 2);
        Assert.True(events[0].Reset);
        Assert.Equal("Goodbye", events[1].Text);
        Assert.Equal("Goodbye", other.PartialForPause(new("Goodbye", null), toolCallStarted: true)!.Content);

        // A continuation's deltas follow the partial, and the turn is the partial plus what was added.
        var continued = new ResumedTurnStream(new RunResumePartial { Content = "Hello wor" }, continuing: true, broadcaster, claim);
        continued.ShowPartial();
        continued.Content("ld!");
        events = await Drain(subscription, 2);
        Assert.Equal(["Hello wor", "ld!"], events.Select(item => item.Text!));
        Assert.Equal(9, continued.ContinuedContentBytes);
        var turn = continued.Continued(new HarnessTurnResult(null, null, "ld!", null, [], new(1, 1, null), HarnessFinishReason.Completed));
        Assert.Equal(("Hello world!", (string?)null), (turn.AssistantContent, turn.ReasoningContent));
        Assert.Equal("Hello world", continued.PartialForPause(new("ld", null), toolCallStarted: false)!.Content);
    }

    // However the regenerated turn is split and interleaved, what is on screen is the regenerated text, or still the partial
    // while the regenerated text has not said anything else.
    [Theory]
    [InlineData("Think.", "Hello wor", "Think.", "Hello world!", false)]
    [InlineData("Think.", "Hello wor", "Think.", "Hel", false)]
    [InlineData("Think.", "Hello wor", "Thi", "", false)]
    [InlineData("Think.", "Hello wor", "Think. More.", "", true)]
    [InlineData("Think.", "Hello wor", "Thi", "Hello wor", true)]
    [InlineData("Think.", "Hello wor", "Think.", "Hello, world", true)]
    [InlineData("Think.", "", "Think. More.", "Hi", true)]
    [InlineData("Think.", "", "Think. More.", "", false)]
    [InlineData("", "Hello wor", "Thought", "Hello world!", true)]
    public void ARegeneratedTurnShowsTheSameTextHoweverItIsSplit(string shownReasoning, string shownContent,
        string reasoning, string content, bool diverges)
    {
        foreach (var size in new[] { 1, 2, 5, 100 })
        {
            using var broadcaster = new AssistantDeltaBroadcaster();
            var claim = new RunWorker.RunClaim(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
                null, "model", null, TimeSpan.FromSeconds(30));
            Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
            using var subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;
            var stream = new ResumedTurnStream(new RunResumePartial { Content = shownContent, Reasoning = shownReasoning },
                continuing: false, broadcaster, claim);
            var (screen, resets) = (new Dictionary<bool, string> { [false] = "", [true] = "" }, 0);
            void Read()
            {
                while (subscription.Reader.TryRead(out var item))
                {
                    if (item.Reset && item.Boundary != 0) resets++;
                    screen[item.Reasoning] = (item.Reset ? "" : screen[item.Reasoning]) + item.Text;
                }
            }
            stream.ShowPartial();
            Read();
            resets = 0;
            foreach (var delta in reasoning.Chunk(size)) { stream.Reasoning(new(delta)); Read(); }
            foreach (var delta in content.Chunk(size)) { stream.Content(new(delta)); Read(); }

            string Longer(string shown, string regenerated) => regenerated.Length > shown.Length ? regenerated : shown;
            Assert.Equal(diverges, resets > 0);
            Assert.Equal(diverges ? (reasoning, content) : (Longer(shownReasoning, reasoning), Longer(shownContent, content)),
                (screen[true], screen[false]));
        }
    }

    [Fact]
    public void CancellingARunNoWorkerHoldsTellsThePauseSide()
    {
        using var coordinator = new RunCancellationCoordinator();
        var told = new List<Guid>();
        coordinator.UnregisteredCancellation = told.Add;
        var executing = Guid.NewGuid();
        using (var registration = coordinator.Register(executing, CancellationToken.None))
        {
            coordinator.Cancel(executing);
            Assert.True(registration.Token.IsCancellationRequested);
        }
        var paused = Guid.NewGuid();
        coordinator.Cancel(paused);
        Assert.Equal([paused], told);
    }

    private static async Task<List<AssistantDeltaBroadcaster.DeltaEvent>> Drain(AssistantDeltaBroadcaster.Subscription subscription, int count)
    {
        // Text and resets only (the broadcaster also marks where reasoning starts).
        var events = new List<AssistantDeltaBroadcaster.DeltaEvent>();
        while (events.Count < count)
        {
            var delta = await subscription.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (delta.Text is not null || delta is { Reset: true, Reasoning: false }) events.Add(delta);
        }
        return events;
    }

    // The prober's timer for the outage's next attempt is armed (see ManualTimeProvider.HasTimerDueAt).
    internal static Task Armed(ManualTimeProvider time, ProviderOutageTracker tracker, Guid providerId) =>
        Eventually(() => tracker.Get(providerId) is { } outage && time.HasTimerDueAt(new DateTimeOffset(outage.NextAttemptAt, TimeSpan.Zero)));

    internal static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition was not reached.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    internal sealed class ScriptedProbe : IProviderOutageProbe
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, Queue<ProviderProbeResult>> _next = [];
        private readonly Dictionary<Guid, int> _calls = [];

        internal void Next(Guid providerId, ProviderProbeResult result)
        {
            lock (_gate)
            {
                if (!_next.TryGetValue(providerId, out var queue)) _next[providerId] = queue = new();
                queue.Enqueue(result);
            }
        }

        internal int Calls(Guid providerId)
        {
            lock (_gate) return _calls.GetValueOrDefault(providerId);
        }

        public Task<ProviderProbeResult> ProbeAsync(Guid providerId, Guid ownerUserId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _calls[providerId] = _calls.GetValueOrDefault(providerId) + 1;
                return Task.FromResult(_next.TryGetValue(providerId, out var queue) && queue.Count > 0
                    ? queue.Dequeue() : ProviderProbeResult.Down("health check unavailable"));
            }
        }
    }

    internal sealed class RecordingOutageStore : IProviderOutageStore
    {
        internal List<ProviderOutageSnapshot> Saved { get; } = [];
        internal List<Guid> Deleted { get; } = [];

        public Task SaveAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken)
        {
            lock (Saved) Saved.Add(outage);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid providerId, CancellationToken cancellationToken)
        {
            lock (Deleted) Deleted.Add(providerId);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingListener : IProviderOutageListener
    {
        internal List<ProviderOutageSnapshot> Changed { get; } = [];
        internal List<(Guid, ProviderConfig)> Recovered { get; } = [];
        internal List<(Guid, string)> Gone { get; } = [];

        public Task OutageChangedAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken)
        {
            lock (Changed) Changed.Add(outage);
            return Task.CompletedTask;
        }

        public Task ProviderRecoveredAsync(Guid providerId, ProviderConfig live, CancellationToken cancellationToken)
        {
            lock (Recovered) Recovered.Add((providerId, live));
            return Task.CompletedTask;
        }

        public Task ProviderGoneAsync(Guid providerId, string reason, CancellationToken cancellationToken)
        {
            lock (Gone) Gone.Add((providerId, reason));
            return Task.CompletedTask;
        }
    }
}

// A clock that moves only when a test advances it, firing the timers that come due.
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<Timer> _timers = [];
    private readonly DateTimeOffset _start = start;
    private DateTimeOffset _now = start;

    internal TimeSpan Elapsed { get { lock (_gate) return _now - _start; } }
    internal int PendingTimers { get { lock (_gate) return _timers.Count; } }
    // A prober computes its wait and then arms the timer relative to the clock at that moment, so a test advances only once the
    // timer is armed; otherwise an advance in between pushes the attempt past the time the test expects.
    internal bool HasTimerDueAt(DateTimeOffset due) { lock (_gate) return _timers.Any(timer => timer.Due == due); }

    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }
    public override long GetTimestamp() { lock (_gate) return _now.UtcTicks; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    internal void Advance(TimeSpan by)
    {
        Timer[] due;
        lock (_gate)
        {
            _now += by;
            due = [.. _timers.Where(timer => timer.Due <= _now)];
            foreach (var timer in due) _timers.Remove(timer);
        }
        foreach (var timer in due) timer.Fire();
    }

    private sealed class Timer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        internal DateTimeOffset Due { get; private set; }

        internal void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = owner._now + dueTime;
                if (dueTime <= TimeSpan.Zero) { ThreadPool.QueueUserWorkItem(_ => Fire()); return true; }
                owner._timers.Add(this);
            }
            return true;
        }

        public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
