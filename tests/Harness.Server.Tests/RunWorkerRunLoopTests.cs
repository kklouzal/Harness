using System.Net;
using System.Text;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The deferred-tool run loop's bounded recoveries and limits against the real
// OpenAI-compatible adapter and durable history: transient provider retries,
// output-limit continuation, the per-agent step limit and boundary steering.
public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed class CancellableStubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    // Records each requested retry delay. Firing timers immediately keeps the test
    // fast; a provider that never fires them models a pending backoff. A timer created
    // unarmed is a deadline (CancellationTokenSource arms it with CancelAfter), here the
    // provider's inactivity deadline: it runs in real time unless the test owns it
    // (manualDeadlines), in which case it elapses only when the test says the provider
    // has been silent that long (ElapseDeadline), however slowly the host runs.
    private sealed class RetryDelayTimeProvider(bool fire = true, bool manualDeadlines = false) : TimeProvider
    {
        private readonly List<TimeSpan> _delays = [];
        private Deadline? _armed;
        internal TimeSpan[] Delays { get { lock (_delays) return _delays.ToArray(); } }
        internal TaskCompletionSource FirstDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
                return manualDeadlines ? new Deadline(this, callback, state) : base.CreateTimer(callback, state, dueTime, period);
            lock (_delays) _delays.Add(dueTime);
            FirstDelay.TrySetResult();
            if (fire) ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Timer();
        }

        // The armed deadline passes now. Called where the fake provider goes silent, which is after the call armed it.
        internal void ElapseDeadline()
        {
            Deadline? armed;
            lock (_delays) armed = _armed;
            Assert.NotNull(armed);
            armed.Fire();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class Deadline(RetryDelayTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            internal void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._delays)
                {
                    if (dueTime != Timeout.InfiniteTimeSpan) owner._armed = this;
                    else if (owner._armed == this) owner._armed = null;
                }
                return true;
            }

            public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static string LengthStream(string? content, string? toolId = null, string? toolName = null,
        string? toolArguments = null)
    {
        object delta = toolId is null
            ? new { role = "assistant", content }
            : new
            {
                role = "assistant",
                content,
                tool_calls = new[] { new { index = 0, id = toolId, type = "function", function = new { name = toolName, arguments = toolArguments } } }
            };
        return "data: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } }) + "\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"length\"}]}\n\n"
            + UsageChunk(10, 8) + "data: [DONE]\n\n";
    }

    private static async Task ExecuteAsync(string connectionString, string sql, Guid id, object? value = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        if (value is not null) command.Parameters.AddWithValue("value", value);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<T?> ScalarAsync<T>(string connectionString, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        var value = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return value is DBNull or null ? default : (T)value;
    }

    private static async Task<string> UserInputAsync(string connectionString, Guid runId) =>
        (await ScalarAsync<string>(connectionString,
            "SELECT content FROM messages WHERE run_id=@id AND role='user' AND run_sequence=0", runId))!;

    private static string Body(HttpRequestMessage request) => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();

    // ---- Step limit ----------------------------------------------------------------

    // ---- Transient provider retries --------------------------------------------------

    private sealed class BreakingStream(string prefix) : Stream
    {
        private readonly byte[] _prefix = Encoding.UTF8.GetBytes(prefix);
        private int _position;
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= _prefix.Length) throw new IOException("Connection reset by peer.");
            var count = Math.Min(buffer.Length, _prefix.Length - _position);
            _prefix.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return ValueTask.FromResult(count);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---- Output-limit continuation ---------------------------------------------------

    // ---- Boundary steering --------------------------------------------------------

    private static RunSteeringService SteeringService(Fixture fixture, HttpClient client,
        AssistantDeltaBroadcaster broadcaster, UserNotificationBroadcaster notifications, RunCancellationCoordinator cancellation)
    {
        var factory = new FixedClientFactory(client);
        var plugin = new LlamaCppProviderAdapter(CreateProviderContextService(), new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        return new RunSteeringService(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
            new ProviderPluginDescriptorCatalog([plugin]), new RunSteeringCoordinator(), cancellation, broadcaster, notifications);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerRunLoopCases
    {
        [PostgreSqlFact]
        public async Task StepLimitKeepsTheToolCatalogueOnTheFinalCallAndRejectsItsToolCalls()
        {
            var fixture = await CreateFixture();
            try
            {
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET step_limit=2 WHERE id=@id", fixture.RunId);
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream("first", ExecTool.Name, "{\"command\":\"printf one\"}"))
                        : Sse(HttpStatusCode.OK, ToolStream("second", ExecTool.Name, "{\"command\":\"printf two\"}",
                            assistantContent: "Status: step one ran; next, run step two."));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                Assert.Equal(2, claim.StepLimit);

                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, workspace, client, claim, providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label, execRuntime: runtime));

                Assert.Equal(RunStepLimit.ToolCallsFailure(label, 2, [ExecTool.Name]), failure.Message);
                Assert.Equal(2, requests.Count);
                Assert.Equal(1, runtime.CallCount);
                var notice = RunStepLimit.Notice(2);
                var final = RequestMessages(requests[1]);
                Assert.Equal(("user", notice), (final[^1].GetProperty("role").GetString(), final[^1].GetProperty("content").GetString()));
                // Cache-stable prefix: identical tool definitions and tool choice, and the
                // first request's messages unchanged in front of the new tail.
                Assert.Equal(requests[0].GetProperty("tools").GetRawText(), requests[1].GetProperty("tools").GetRawText());
                Assert.Equal(requests[0].GetProperty("tool_choice").GetRawText(), requests[1].GetProperty("tool_choice").GetRawText());
                Assert.Equal(RequestMessages(requests[0]).Select(message => message.GetRawText()),
                    final[..RequestMessages(requests[0]).Length].Select(message => message.GetRawText()));

                var tools = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(["succeeded", "malformed_arguments"], tools.Select(tool => tool.Status));
                Assert.Contains(RunStepLimit.ToolRejection(2), tools[1].ProviderResultContent, StringComparison.Ordinal);
                Assert.Equal("step_limit", await ScalarAsync<string>(fixture.ConnectionString,
                    "SELECT stop_reason FROM runs WHERE id=@id", fixture.RunId));
                // The final text is kept with its rejected call.
                Assert.Contains("Status: step one ran; next, run step two.",
                    (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Messages);
                Assert.Equal("Second user\n\n" + notice, await UserInputAsync(fixture.ConnectionString, fixture.RunId));
                var append = Assert.Single(await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(("internal_wake", RunStepLimit.NoticeReceipt(fixture.RunId)), (append.Origin, append.Receipt));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task StepLimitOfOneAsksForTheSummaryFirstAndReplaysTheNotice()
        {
            var fixture = await CreateFixture();
            try
            {
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET step_limit=1 WHERE id=@id", fixture.RunId);
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(HttpStatusCode.OK, TextStream(requests.Count == 1 ? "Nothing started yet; next: inspect the repo." : "Continued."));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var workspace = Workspace(fixture);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp), providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label);

                var notice = RunStepLimit.Notice(1);
                Assert.Equal(notice, RequestMessages(requests[0])[^1].GetProperty("content").GetString());
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal("step_limit", await ScalarAsync<string>(fixture.ConnectionString,
                    "SELECT stop_reason FROM runs WHERE id=@id", fixture.RunId));

                // A later run snapshots the agent's (unlimited) setting and replays the
                // notice where the earlier run sent it, never as user intent.
                var continuedId = await QueueToolReplayContinuationAsync(fixture);
                Assert.Null(await ScalarAsync<int?>(fixture.ConnectionString, "SELECT step_limit FROM runs WHERE id=@id", continuedId));
                var continued = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                Assert.Null(continued.StepLimit);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, continued,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label);
                var replay = RequestMessages(requests[1]);
                Assert.Equal(2, AssertExtends(requests[0], requests[1]).Length);
                Assert.Equal("Continue after failed tool correction.", replay[^1].GetProperty("content").GetString());
                Assert.Null(await ScalarAsync<string>(fixture.ConnectionString, "SELECT stop_reason FROM runs WHERE id=@id", continuedId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A cron run's claim carries the scheduler's deadline. Inside the wrap-up margin before it, the next provider call is
        // the last: the time-limit notice, no tool runs, and a text reply is the run's successful result (no stop reason).
        [PostgreSqlFact]
        public async Task ACronRunNearItsTimeLimitGetsOneFinalReplyWithoutTools()
        {
            foreach (var answersWithText in new[] { true, false })
            {
                var fixture = await CreateFixture();
                try
                {
                    await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                    {
                        await connection.OpenAsync();
                        await using var cron = new NpgsqlCommand("""
                            INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,next_run_at)
                            SELECT @job,owner_user_id,agent_id,id,'Sweep.',86400,600,false,clock_timestamp()+interval '1 day'
                            FROM conversations WHERE id=@conversation;
                            INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for)
                            SELECT @job,@run,owner_user_id,agent_id,id,clock_timestamp() FROM conversations WHERE id=@conversation;
                            """, connection);
                        cron.Parameters.AddWithValue("job", Guid.NewGuid());
                        cron.Parameters.AddWithValue("conversation", fixture.ConversationId);
                        cron.Parameters.AddWithValue("run", fixture.RunId);
                        await cron.ExecuteNonQueryAsync();
                    }
                    var requests = new List<JsonElement>();
                    using var client = new HttpClient(new StubHandler(async request =>
                    {
                        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                        requests.Add(body.RootElement.Clone());
                        return Sse(HttpStatusCode.OK, answersWithText
                            ? TextStream("Report: two listings checked; the rest were not covered.")
                            : ToolStream("late", ExecTool.Name, "{\"command\":\"printf more\"}"));
                    }));
                    var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                    var workspace = Workspace(fixture);
                    var runtime = new RecordingExecRuntime(workspace);
                    var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                    Assert.Equal(600, claim.CronMaxRunSeconds);
                    var started = await ScalarAsync<DateTime>(fixture.ConnectionString, "SELECT started_at FROM runs WHERE id=@id", fixture.RunId);
                    Assert.Equal(started.AddSeconds(600), claim.CronDeadline);
                    Assert.Equal(started.AddSeconds(500), claim.CronWrapUpAt);
                    // Already inside the margin.
                    claim = claim with { CronDeadline = DateTime.UtcNow.AddSeconds(30) };

                    var run = () => ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                        providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, execRuntime: runtime);
                    if (answersWithText) await run();
                    else Assert.Equal(ScheduledRunTimeLimit.ToolCallsFailure(label, 600, [ExecTool.Name]),
                        (await Assert.ThrowsAsync<InvalidOperationException>(run)).Message);

                    var request = Assert.Single(requests);
                    Assert.Equal(ScheduledRunTimeLimit.Notice(600), RequestMessages(request)[^1].GetProperty("content").GetString());
                    Assert.NotEqual(JsonValueKind.Undefined, request.GetProperty("tools").ValueKind);
                    Assert.Equal(0, runtime.CallCount);
                    Assert.Null(await ScalarAsync<string>(fixture.ConnectionString, "SELECT stop_reason FROM runs WHERE id=@id", fixture.RunId));
                    var append = Assert.Single(await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId));
                    Assert.Equal(("internal_wake", ScheduledRunTimeLimit.NoticeReceipt(fixture.RunId)), (append.Origin, append.Receipt));
                    if (answersWithText)
                    {
                        Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                    }
                    else
                    {
                        var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                        Assert.Contains(ScheduledRunTimeLimit.ToolRejection(600), tool.ProviderResultContent, StringComparison.Ordinal);
                    }
                }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }

        [Fact]
        public void TheWrapUpMarginIsASixthOfTheLimitAndAtMostTenMinutes()
        {
            Assert.Equal(TimeSpan.FromSeconds(10), ScheduledRunTimeLimit.WrapUpMargin(60));
            Assert.Equal(TimeSpan.FromMinutes(5), ScheduledRunTimeLimit.WrapUpMargin(1_800));
            Assert.Equal(TimeSpan.FromMinutes(10), ScheduledRunTimeLimit.WrapUpMargin(3_600));
            Assert.Equal(TimeSpan.FromMinutes(10), ScheduledRunTimeLimit.WrapUpMargin(30 * 86_400));
            Assert.Null(ScheduledRunTimeLimit.WrapUpAt(null, 3_600));
            Assert.Equal("60-minute", ScheduledRunTimeLimit.Minutes(3_600));
        }

        [PostgreSqlFact]
        public async Task RunsSnapshotTheAgentStepLimitAtAdmission()
        {
            var fixture = await CreateFixture();
            try
            {
                Assert.Null(await ScalarAsync<int?>(fixture.ConnectionString, "SELECT step_limit FROM runs WHERE id=@id", fixture.RunId));
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@id", fixture.RunId);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE agents SET step_limit=@value WHERE id=@id", fixture.AgentId, 7);
                var queued = await QueueToolReplayContinuationAsync(fixture);
                Assert.Equal(7, await ScalarAsync<int>(fixture.ConnectionString, "SELECT step_limit FROM runs WHERE id=@id", queued));
                // Editing the agent later does not change a run already admitted.
                await ExecuteAsync(fixture.ConnectionString, "UPDATE agents SET step_limit=@value WHERE id=@id", fixture.AgentId, 3);
                Assert.Equal(7, await ScalarAsync<int>(fixture.ConnectionString, "SELECT step_limit FROM runs WHERE id=@id", queued));
                await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(fixture.ConnectionString,
                    "UPDATE agents SET step_limit=0 WHERE id=@id", fixture.AgentId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task TransientFailuresBeforeOutputAreRetriedWithBoundedBackoffAndRetryAfter()
        {
            var fixture = await CreateFixture();
            try
            {
                var bodies = new List<string>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    switch (bodies.Count)
                    {
                        case 1: return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                        case 2: throw new HttpRequestException("Connection refused");
                        case 3:
                            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                            limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(9));
                            return limited;
                        default: return Sse(HttpStatusCode.OK, TextStream("Recovered.", promptTokens: 4, completionTokens: 2));
                    }
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var time = new RetryDelayTimeProvider();
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client,
                    await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp), providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label, timeProvider: time);

                Assert.Equal(4, bodies.Count);
                Assert.Single(bodies.Distinct());
                Assert.Equal(
                    [ProviderTransientRetry.Backoff(fixture.RunId, 1, 1), ProviderTransientRetry.Backoff(fixture.RunId, 1, 2),
                     TimeSpan.FromSeconds(9)],
                    time.Delays);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(2, state.AssistantCount); // the fixture's earlier answer and this one
                Assert.Equal((4L, 2L), (state.PromptTokens!.Value, state.CompletionTokens!.Value));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task TransientRetriesStopAtTheirBoundAndNonTransientFailuresAreNotRetried()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = 0;
                var status = HttpStatusCode.BadGateway;
                TimeSpan? retryAfter = null;
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    requests++;
                    var response = new HttpResponseMessage(status);
                    if (retryAfter is { } delay) response.Headers.RetryAfter = new(delay);
                    return Task.FromResult(response);
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var time = new RetryDelayTimeProvider();
                var first = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                var exhausted = await Assert.ThrowsAnyAsync<ProviderUnavailableException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), client, first,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, timeProvider: time));
                Assert.Equal(1 + ProviderTransientRetry.MaxRetries, requests);
                Assert.Equal($"{label} returned HTTP 502 (BadGateway) (after 4 attempts).", exhausted.Message);
                Assert.Equal(ProviderTransientRetry.MaxRetries, time.Delays.Length);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='failed', completed_at=clock_timestamp() WHERE id=@id", fixture.RunId);

                foreach (var (refused, hint, expected) in new (HttpStatusCode, TimeSpan?, string)[]
                {
                    (HttpStatusCode.BadRequest, null, $"{label} returned HTTP 400 (BadRequest)."),
                    (HttpStatusCode.Unauthorized, null, $"{label} returned HTTP 401 (Unauthorized)."),
                    (HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(5),
                        $"{label} returned HTTP 429 (TooManyRequests); the provider asked to retry after 300 s, beyond Harness's 60 s retry limit, so it was not retried."),
                })
                {
                    var queued = await QueueToolReplayContinuationAsync(fixture);
                    (status, retryAfter, requests) = (refused, hint, 0);
                    var delays = time.Delays.Length;
                    var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                    Assert.Equal(queued, claim.Id);
                    var failure = await Assert.ThrowsAnyAsync<ProviderUnavailableException>(() => ExecuteClaimedRunAsync(
                        fixture.ConnectionString, null, Workspace(fixture), client, claim,
                        providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, timeProvider: time));
                    Assert.Equal(expected, failure.Message);
                    Assert.Equal(1, requests);
                    Assert.Equal(delays, time.Delays.Length);
                    await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='failed', completed_at=clock_timestamp() WHERE id=@id", queued);
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task StreamedOutputIsNeverRetriedAndATimeoutBeforeOutputRetriesOnce()
        {
            var fixture = await CreateFixture();
            try
            {
                // Content reached the client, then the stream broke: the partial text is
                // saved and the run fails; repeating the call could duplicate it.
                var requests = 0;
                using var broken = new HttpClient(new StubHandler(_ =>
                {
                    requests++;
                    return Task.FromResult(Sse(HttpStatusCode.OK, new BreakingStream(
                        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Partial answer\"},\"finish_reason\":null}]}\n\n")));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, broken);
                var time = new RetryDelayTimeProvider(manualDeadlines: true);
                var brokenClaim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamUnavailableException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), broken, brokenClaim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, timeProvider: time));
                Assert.Equal(1, requests);
                Assert.Empty(time.Delays);
                Assert.Contains("Partial answer", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Messages);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='failed', completed_at=clock_timestamp() WHERE id=@id", fixture.RunId);

                // No byte arrived before the provider's inactivity deadline: retried once. The deadline is the
                // test's: it passes while a call is pending and unanswered, never during the call that answers.
                var attempts = 0;
                var succeedOnSecond = true;
                using var slow = new HttpClient(new CancellableStubHandler(async (_, token) =>
                {
                    if (++attempts == 1 || !succeedOnSecond)
                    {
                        time.ElapseDeadline();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    return Sse(HttpStatusCode.OK, TextStream("After the timeout."));
                }));
                (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, slow);
                foreach (var second in new[] { true, false })
                {
                    (attempts, succeedOnSecond, time) = (0, second, new RetryDelayTimeProvider(manualDeadlines: true));
                    var queued = await QueueToolReplayContinuationAsync(fixture);
                    var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                    Assert.Equal(queued, claim.Id);
                    var run = ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), slow, claim,
                        providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                        timeProvider: time);
                    if (second)
                    {
                        await run;
                        Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, queued, fixture.ConversationId)).Status);
                    }
                    else
                    {
                        var failure = await Assert.ThrowsAsync<RunWorker.ProviderCallTimeoutException>(() => run);
                        Assert.Equal(2, failure.Attempts);
                        Assert.Equal("Provider call timed out (after 2 attempts).", RunWorker.FailureText(failure));
                        await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='failed', completed_at=clock_timestamp() WHERE id=@id", queued);
                    }
                    Assert.Equal(2, attempts);
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CancellationDuringRetryBackoffEndsTheRunWithoutAnotherCall()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = 0;
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    requests++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var time = new RetryDelayTimeProvider(fire: false);
                using var cancellation = new CancellationTokenSource();
                var run = ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client,
                    await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp), cancellationToken: cancellation.Token,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, timeProvider: time);
                await time.FirstDelay.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                Assert.Equal(1, requests);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task TextCutAtTheOutputLimitIsKeptAndContinuedAtMostTwice()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonElement>();
                var cuts = 1;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(HttpStatusCode.OK, requests.Count <= cuts
                        ? LengthStream($"Part {requests.Count}.")
                        : TextStream("and the end."));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var workspace = Workspace(fixture);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp), providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label);

                Assert.Equal(2, requests.Count);
                var second = RequestMessages(requests[1]);
                Assert.Equal(("assistant", "Part 1."), (second[^2].GetProperty("role").GetString(), second[^2].GetProperty("content").GetString()));
                Assert.Equal(("user", OutputLimitContinuation.Notice), (second[^1].GetProperty("role").GetString(), second[^1].GetProperty("content").GetString()));
                var rows = await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(
                    [new TextualTurnRow("user", 0, "Second user\n\n" + OutputLimitContinuation.Notice),
                     new TextualTurnRow("assistant", 1, "Part 1."), new TextualTurnRow("assistant", 2, "and the end.")],
                    rows);
                var append = Assert.Single(await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("internal_wake", append.Origin);
                Assert.StartsWith("output_limit_continuation:", append.Receipt, StringComparison.Ordinal);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);

                // Three cuts in one run: two continuations, then the third fails as before.
                cuts = 3;
                requests.Clear();
                var queued = await QueueToolReplayContinuationAsync(fixture);
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
                    ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                        providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label));
                Assert.Equal(3, requests.Count);
                Assert.Contains("exhausted its completion-token budget", failure.Message, StringComparison.Ordinal);
                Assert.Equal(["Part 1.", "Part 2.", "Part 3."],
                    (await ReadRunOutputRowsAsync(fixture.ConnectionString, queued)).Where(row => row.Kind == "assistant").Select(row => row.Content));
                Assert.Equal(2, (await ReadInputAppendsAsync(fixture.ConnectionString, queued)).Length);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ToolCallsCutAtTheOutputLimitNeverRunAndReceiveTheCutOffReceipt()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(HttpStatusCode.OK, requests.Count switch
                    {
                        // Complete-looking JSON still never runs from a stopped response.
                        1 => LengthStream("Running it.", "cut-1", ExecTool.Name, "{\"command\":\"printf one\"}"),
                        2 => LengthStream(null, "cut-2", FileTools.CreateName, "{\"path\":\"big.txt\",\"content\":\"abc"),
                        _ => TextStream("Split into smaller calls next time."),
                    });
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp), providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label, execRuntime: runtime);

                Assert.Equal(0, runtime.CallCount);
                Assert.False(File.Exists(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "big.txt")));
                var tools = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal([("cut-1", "malformed_arguments"), ("cut-2", "malformed_arguments")],
                    tools.Select(tool => (tool.ProviderCallId, tool.Status)));
                Assert.Contains("reached its output limit (finish_reason length) after 24 bytes of arguments for 'exec'",
                    tools[0].ProviderResultContent, StringComparison.Ordinal);
                Assert.Contains("'file_create', so the call was cut off and no tool ran", tools[1].ProviderResultContent, StringComparison.Ordinal);
                // The next request answers the cut call with that receipt, under its call ID.
                var second = RequestMessages(requests[1]);
                Assert.Equal("cut-1", second[^1].GetProperty("tool_call_id").GetString());
                Assert.Contains("no tool ran", second[^1].GetProperty("content").GetString(), StringComparison.Ordinal);
                Assert.Equal("Running it.", second[^2].GetProperty("content").GetString());
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                Assert.Empty(await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task SteeringDuringToolExecutionJoinsTheRunAtTheNextToolBoundary()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(HttpStatusCode.OK, requests.Count == 1
                        ? ToolStream("work", ExecTool.Name, "{\"command\":\"printf working\"}")
                        : TextStream("Checked the tests as well."));
                }));
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var notifications = new UserNotificationBroadcaster();
                using var cancellation = new RunCancellationCoordinator();
                var steering = SteeringService(fixture, client, broadcaster, notifications, cancellation);
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var workspace = Workspace(fixture);
                RunSteeringRequestOutcome? accepted = null;
                var runtime = new RecordingExecRuntime(workspace)
                {
                    ExecutionOverride = async token =>
                    {
                        accepted = await steering.ApplyAsync(fixture.UserId, fixture.RunId, "steer-tools",
                            "Also run the tests.", token);
                        return await ExecTool.ExecuteAsync("printf working", workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                            TimeSpan.FromSeconds(10), token, Guid.NewGuid());
                    }
                };
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp), providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label, execRuntime: runtime);

                Assert.Equal(RunSteeringRequestStatus.Pending, accepted!.Status);
                Assert.Equal(2, requests.Count);
                // After the saved tool result and before the next call, as the user's own words.
                var second = RequestMessages(requests[1]);
                Assert.Equal("tool", second[^2].GetProperty("role").GetString());
                Assert.Equal(("user", "[User steering follow-up]\nAlso run the tests."),
                    (second[^1].GetProperty("role").GetString(), second[^1].GetProperty("content").GetString()));
                Assert.Equal("Second user\n\n[User steering follow-up]\nAlso run the tests.",
                    await UserInputAsync(fixture.ConnectionString, fixture.RunId));
                var append = Assert.Single(await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(("user_steering", "steer-tools"), (append.Origin, append.Receipt));
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                // Delivered in this run: nothing becomes a next turn, and a replay reports delivery.
                Assert.Equal(0L, await ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM runs WHERE conversation_id=@id AND status='queued'", fixture.ConversationId));
                Assert.Equal(RunSteeringRequestStatus.Steered, (await steering.ApplyAsync(fixture.UserId, fixture.RunId,
                    "steer-tools", "Also run the tests.", TestContext.Current.CancellationToken)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Given while the run still prepares (its context is read, or summarized): the request that follows carries it.
        [PostgreSqlFact]
        public async Task SteeringBeforeTheFirstRequestIsPartOfIt()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(HttpStatusCode.OK, TextStream("Checked the tests as well."));
                }));
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var notifications = new UserNotificationBroadcaster();
                using var cancellation = new RunCancellationCoordinator();
                var steering = SteeringService(fixture, client, broadcaster, notifications, cancellation);
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                Assert.Equal(RunSteeringRequestStatus.Pending, (await steering.ApplyAsync(fixture.UserId, fixture.RunId, "steer-early",
                    "Also run the tests.", TestContext.Current.CancellationToken)).Status);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim, providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label);

                var messages = RequestMessages(Assert.Single(requests));
                Assert.Equal(["Second user", "[User steering follow-up]\nAlso run the tests."],
                    messages.TakeLast(2).Select(message => message.GetProperty("content").GetString()));
                Assert.Equal(0L, await ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM runs WHERE conversation_id=@id AND status='queued'", fixture.ConversationId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A notice that waited for the next turn joins its input before the first request. It is no later message of its own: a
        // new native thread takes the run's last user message as its request, which must hold what the user asked.
        [PostgreSqlFact]
        public async Task ANoticeAtTheStartOfARunIsPartOfItsRequest()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                await ExecuteAsync(fixture.ConnectionString, """
                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                    SELECT gen_random_uuid(),owner_user_id,conversation_id,'runtime',gen_random_uuid(),'[Harness execution runtime started]',
                           clock_timestamp()-interval '1 second'
                    FROM runs WHERE id=@id;
                    """, fixture.RunId);
                using var wakeSignal = new ConversationWakeSignal();
                IReadOnlyList<HarnessMessage>? sent = null;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null,
                    Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString)),
                    providerTurnExecutor: new DelegateTurnExecutor((_, request, _) =>
                    {
                        sent = request.Messages;
                        return Task.FromResult(new HarnessTurnResult("thread", "turn", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed));
                    }),
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    conversationWakeStore: new ConversationWakeStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), wakeSignal));
                var request = CodexMessageTranslator.Translate(sent!, resumedThread: false).UserText;
                Assert.StartsWith("Second user\n\n[Harness event delivered between provider calls]\n", request, StringComparison.Ordinal);
                Assert.Contains("[Harness execution runtime started]", request, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The prompt cache: whatever a run sent, the next run's prompt, rebuilt from the database, starts with the same
        // bytes. Events that arrive during a run are stored with its first message, but were sent after the work until then.
        [PostgreSqlTheory]
        [InlineData(ProviderTypes.LlamaCpp)]
        [InlineData(ProviderTypes.TensorFold)]
        public async Task ARebuiltPromptStartsWithTheBytesTheEarlierRunSent(string providerType)
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(HttpStatusCode.OK, requests.Count switch
                    {
                        // Events arrive while the first and the third step's commands run.
                        1 => ToolStream("first", ExecTool.Name, "{\"command\":\"printf first\"}", assistantContent: "Starting.", reasoningContent: "Look first."),
                        2 => LengthStream("Cut here"),
                        3 => ToolStream("second", ExecTool.Name, "{\"command\":\"printf second\"}", reasoningContent: "Then act."),
                        4 => TextStream(TextualToolCallTests.DsmlReply),
                        5 => ToolCallsStream(new[] { "third", "fourth" }.Select((id, index) => new
                        {
                            index,
                            id,
                            type = "function",
                            function = new { name = ExecTool.Name, arguments = $"{{\"command\":\"printf {id}\"}}" }
                        })),
                        6 => TextStream("Done.", reasoningContent: "All there."),
                        _ => TextStream("Continued.")
                    });
                }));
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var notifications = new UserNotificationBroadcaster();
                using var cancellation = new RunCancellationCoordinator();
                using var wakeSignal = new ConversationWakeSignal();
                var steering = SteeringService(fixture, client, broadcaster, notifications, cancellation);
                var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), wakeSignal);
                var (executor, metrics, label) = TextualCallProvider(providerType, client);
                var workspace = Workspace(fixture);
                var commands = 0;
                Task SteerAsync(string id, string text) => steering.ApplyAsync(fixture.UserId, fixture.RunId, id, text, CancellationToken.None);
                var runtime = new RecordingExecRuntime(workspace)
                {
                    ExecutionOverride = async token =>
                    {
                        switch (++commands)
                        {
                            case 1:
                                // A wake and two follow-ups reach one boundary; offsets count the emoji once.
                                await ExecuteAsync(fixture.ConnectionString, """
                                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                                    SELECT gen_random_uuid(),owner_user_id,conversation_id,'runtime',id,'The build is ready 🎉',clock_timestamp()-interval '1 second'
                                    FROM runs WHERE id=@id;
                                    """, fixture.RunId);
                                await SteerAsync("one", "Also run the tests 🙂.");
                                await SteerAsync("two", "And update\n\nthe docs.");
                                break;
                            case 2:
                                await SteerAsync("three", "One more thing.");
                                break;
                        }
                        return await ExecTool.ExecuteAsync("printf x", workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                            TimeSpan.FromSeconds(10), token, Guid.NewGuid());
                    }
                };
                async Task RunAsync() => await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    await ClaimForProviderAsync(fixture, providerType), providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, execRuntime: runtime, conversationWakeStore: wakes);

                await RunAsync();
                Assert.Equal((6, 4), (requests.Count, commands));
                string[] Users(int request) => RequestMessages(requests[request]).Where(message => message.GetProperty("role").GetString() == "user")
                    .Select(message => message.GetProperty("content").GetString()!).ToArray();
                for (var step = 1; step < 6; step++) Assert.NotEmpty(AssertExtends(requests[step - 1], requests[step]));
                // Each event is a message of its own, the wake first and the follow-ups of one boundary together.
                var events = Users(5)[2..];
                Assert.Equal(5, events.Length);
                Assert.StartsWith("[Harness event delivered between provider calls]\n", events[0], StringComparison.Ordinal);
                Assert.Contains("The build is ready 🎉", events[0], StringComparison.Ordinal);
                Assert.Equal("[User steering follow-up]\nAlso run the tests 🙂.\n\n[User steering follow-up]\nAnd update\n\nthe docs.", events[1]);
                Assert.Equal(OutputLimitContinuation.Notice, events[2]);
                Assert.Equal("[User steering follow-up]\nOne more thing.", events[3]);
                Assert.StartsWith("[Harness runtime correction]", events[4], StringComparison.Ordinal);
                Assert.Equal("Second user\n\n" + string.Join("\n\n", events), await UserInputAsync(fixture.ConnectionString, fixture.RunId));

                await QueueToolReplayContinuationAsync(fixture);
                await RunAsync();
                Assert.Equal([("assistant", "Done."), ("user", "Continue after failed tool correction.")],
                    AssertExtends(requests[5], requests[6]).Select(message =>
                        (message.GetProperty("role").GetString(), message.GetProperty("content").GetString())));

                // A run from before schema 62 keeps the prompt it had: its events stay in its first message.
                await ExecuteAsync(fixture.ConnectionString, "UPDATE messages SET delivered_inputs=NULL WHERE run_id=@id", fixture.RunId);
                await QueueToolReplayContinuationAsync(fixture);
                await RunAsync();
                Assert.Equal("Second user\n\n" + string.Join("\n\n", events), Users(7)[1]);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task SteeringDuringTheFinalProviderCallBecomesTheNextTurn()
        {
            var fixture = await CreateFixture();
            try
            {
                RunSteeringService? steering = null;
                RunSteeringRequestOutcome? accepted = null;
                var requests = 0;
                using var client = new HttpClient(new StubHandler(async _ =>
                {
                    requests++;
                    // Accepted while the provider produces the run's final answer.
                    accepted = await steering!.ApplyAsync(fixture.UserId, fixture.RunId, "steer-final",
                        "Then summarize the diff.", CancellationToken.None);
                    return Sse(HttpStatusCode.OK, TextStream("All done."));
                }));
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var notifications = new UserNotificationBroadcaster();
                using var cancellation = new RunCancellationCoordinator();
                steering = SteeringService(fixture, client, broadcaster, notifications, cancellation);
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client,
                    await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp), providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label);

                Assert.Equal(1, requests);
                Assert.Equal(RunSteeringRequestStatus.Pending, accepted!.Status);
                Assert.Equal("Second user", await UserInputAsync(fixture.ConnectionString, fixture.RunId));
                var next = await ScalarAsync<Guid>(fixture.ConnectionString,
                    "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", fixture.ConversationId);
                Assert.Equal("Then summarize the diff.", await UserInputAsync(fixture.ConnectionString, next));
                Assert.Equal("steer-final", await ScalarAsync<string>(fixture.ConnectionString,
                    "SELECT request_id FROM runs WHERE id=@id", next));
                var replay = await steering.ApplyAsync(fixture.UserId, fixture.RunId, "steer-final",
                    "Then summarize the diff.", TestContext.Current.CancellationToken);
                Assert.Equal((RunSteeringRequestStatus.NextTurn, next), (replay.Status, replay.NextRunId!.Value));
                // The promoted turn runs like any other; its own answer completes it.
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                Assert.Equal(next, claim.Id);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
