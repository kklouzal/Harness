using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Pause on provider outage against the real deferred loop, OpenAI-compatible adapters and durable history
// (docs/providers.md#provider-outages): every entry point pauses instead of failing, the paused run holds no worker and
// survives a restart, and its resumption repeats the identical request or continues the interrupted reply, with no
// duplicated text, tool execution or usage. Failures that are not outages still fail exactly as before.
public sealed partial class RunWorkerPostgreSqlTests
{
    internal sealed class PauseHarness : IAsyncDisposable
    {
        private readonly string _connectionString;

        internal PauseHarness(string connectionString)
        {
            _connectionString = connectionString;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build();
            // The probe never runs on its own: the clock is not advanced. Tests end an outage with RecoverAsync.
            Tracker = new ProviderOutageTracker(Probe, new ProviderOutageStore(configuration), NullLogger<ProviderOutageTracker>.Instance,
                new ManualTimeProvider(DateTimeOffset.UtcNow));
            Pauses = new RunProviderPauses(configuration, Tracker, Wake, Broadcaster, Cancellations, NullLogger<RunProviderPauses>.Instance);
        }

        internal ProviderOutageTests.ScriptedProbe Probe { get; } = new();
        internal ProviderOutageTracker Tracker { get; }
        internal RunProviderPauses Pauses { get; }
        internal RunWorkerWakeSignal Wake { get; } = new();
        internal AssistantDeltaBroadcaster Broadcaster { get; } = new();
        internal RunCancellationCoordinator Cancellations { get; } = new();

        // The provider answers again: as in the server, the tracker forgets the outage before its runs resume. Without
        // that, a run would pause again before it sends anything (RunWorker).
        internal async Task RecoverAsync(ProviderConfig live)
        {
            Probe.Next(live.Id, ProviderProbeResult.Up(live));
            Tracker.ProviderChanged(live.Id);
            await TestWait.UntilAsync(async () => !Tracker.IsDown(live.Id)
                && await ScalarAsync<long>(_connectionString, "SELECT count(*) FROM provider_outages WHERE provider_id=@id", live.Id) == 0);
        }

        public async ValueTask DisposeAsync()
        {
            await Tracker.DisposeAsync();
            Broadcaster.Dispose();
            Cancellations.Dispose();
        }
    }

    internal sealed record PauseRow(string Status, bool Paused, bool Resumable, string? Error, RunResumeState? State);

    internal static async Task<PauseRow> ReadPauseAsync(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT status, provider_wait_since IS NOT NULL, provider_wait_resume_at IS NOT NULL, error, provider_wait_state::text
            FROM runs WHERE id=@id
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return new(reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : RunResumeState.Parse(reader.GetString(4)));
    }

    // The claim as stored (its snapshot), and the same claim with the test's provider type for execution.
    private static async Task<(RunWorker.RunClaim Stored, RunWorker.RunClaim Executed)> ClaimStoredAsync(string connectionString,
        string providerType)
    {
        var stored = (await RunWorker.ClaimAsync(connectionString))!;
        return (stored, stored with
        {
            ProviderType = providerType,
            ProviderConfigurationJson = ThinkingTestConfiguration.WithBooleanControl(stored.ProviderConfigurationJson)
        });
    }

    internal static ProviderConfig Live(RunWorker.RunClaim stored) => new(stored.ProviderId, null, stored.ProviderName, stored.ProviderType,
        stored.ProviderBaseUrl, stored.ProviderModel, stored.ProviderRequestTimeout, true, 0, ConfigurationJson: stored.ProviderConfigurationJson);

    private static async Task SetProviderTypeAsync(Fixture fixture, string providerType) =>
        await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET provider_type=@value WHERE id=@id", fixture.RunId, providerType);

    private static async Task<RunWorker.RunClaim> ResumeAsync(Fixture fixture, PauseHarness harness, RunWorker.RunClaim stored,
        string providerType)
    {
        await harness.RecoverAsync(Live(stored));
        var (_, resumed) = await ClaimStoredAsync(fixture.ConnectionString, providerType);
        Assert.Equal(stored.Id, resumed.Id);
        Assert.NotNull(resumed.Resume);
        harness.Pauses.Claimed(resumed.Id);
        return resumed;
    }

    private static string BrokenAfter(object delta) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } }) + "\n\n";

    private static async Task<string[]> RunAssistantMessagesAsync(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT content FROM messages WHERE run_id=@id AND role='assistant' ORDER BY run_sequence", connection);
        command.Parameters.AddWithValue("id", runId);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken)) rows.Add(reader.GetString(0));
        return [.. rows];
    }

    private static string DoesNotContainContinuation(string body)
    {
        Assert.DoesNotContain("continue_final_message", body, StringComparison.Ordinal);
        return body;
    }

    // Fails its model metadata (the thinking-profile discovery behind it) with an unreachable provider, once.
    private sealed class UnreachableMetadataExecutor(IProviderTurnExecutor inner) : IProviderTurnExecutor
    {
        internal int MetadataFailures { get; set; } = 1;
        public string ProviderType => inner.ProviderType;
        public bool SupportsSamplingSeed => inner.SupportsSamplingSeed;
        public bool SupportsAssistantContinuation => inner.SupportsAssistantContinuation;
        public Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken cancellationToken)
        {
            if (MetadataFailures-- > 0)
                throw new ProviderContextUnavailableException("Thinking-profile discovery could not reach the provider.",
                    new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"));
            return inner.GetModelSupportAsync(provider, cancellationToken);
        }
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken) =>
            inner.ExecuteTurnAsync(provider, request, cancellationToken);
    }

    // Another conversation of the fixture's agent with one queued run.
    private static async Task CreateFixtureConversationRunAsync(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        // Separate statements, as CreateFixture: the run's scope trigger must see its conversation.
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Another');
            INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'Another question');
            """, connection);
        command.Parameters.AddWithValue("conversation", Guid.NewGuid());
        command.Parameters.AddWithValue("run", Guid.NewGuid());
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("agent", fixture.AgentId);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    // Sends its prefix, then never another byte until cancelled.
    private sealed class StallingStream(string prefix) : Stream
    {
        private readonly byte[] _prefix = System.Text.Encoding.UTF8.GetBytes(prefix);
        private int _position;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= _prefix.Length) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            var count = Math.Min(buffer.Length, _prefix.Length - _position);
            _prefix.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerProviderOutageCases
    {
        [PostgreSqlFact]
        public async Task PressureNoticeIsSentFromTheNextDeferredRequestOnAndIsNoPartOfTheStoredResult()
        {
            var fixture = await CreateFixture();
            try
            {
                var bodies = new List<string>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    return bodies.Count switch
                    {
                        1 => Sse(HttpStatusCode.OK, ToolStream("one", ExecTool.Name, "{\"command\":\"printf one\"}")),
                        2 => Sse(HttpStatusCode.OK, ToolStream("two", ExecTool.Name, "{\"command\":\"printf two\"}")),
                        _ => Sse(HttpStatusCode.OK, TextStream("Done."))
                    };
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace)
                {
                    Pressure = new(3_600_000_000, 4_294_967_296, 1, 65, 1)
                };
                var owners = new TestOwnerRuntimes(runtime);
                var (_, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime, ownerRuntimes: owners);
                Assert.Equal(3, bodies.Count);
                Assert.DoesNotContain("harness_execution_pressure", bodies[0], StringComparison.Ordinal);
                Assert.Contains("harness_execution_pressure", bodies[1], StringComparison.Ordinal);
                Assert.Contains("CPU quota throttled 65%", bodies[1], StringComparison.Ordinal);
                Assert.Equal(2, bodies[2].Split("harness_execution_pressure").Length);
                AssertEachStartsWithTheOneBefore(bodies);
                Assert.Equal(0, owners.AcquireAttempts);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var query = new NpgsqlCommand("""
                    SELECT count(*) FROM tool_executions
                    WHERE run_id = @run AND provider_result_content LIKE '%harness_execution_pressure%'
                    """, connection);
                query.Parameters.AddWithValue("run", claim.Id);
                Assert.Equal(0L, await query.ExecuteScalarAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ProviderDownAfterQuickRetriesPausesTheRunAndItResumesWithTheIdenticalRequest()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                var bodies = new List<string>();
                var down = true;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    return down ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        : Sse(HttpStatusCode.OK, TextStream("Recovered.", promptTokens: 4, completionTokens: 2));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                var paused = await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, claim, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses));

                // Today's quick retries come first; only then does the run pause, as running, failing nothing.
                Assert.Equal(1 + ProviderTransientRetry.MaxRetries, bodies.Count);
                Assert.Equal("HTTP 503", paused.Outage.Failure);
                var row = await ReadPauseAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(("running", true, false, (string?)null), (row.Status, row.Paused, row.Resumable, row.Error));
                Assert.Null(row.State!.Partial);
                Assert.Equal(1L, await ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM provider_outages WHERE provider_id=@id AND failure='HTTP 503'", stored.ProviderId));
                Assert.True(harness.Tracker.IsDown(stored.ProviderId));
                Assert.Equal(1, (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).AssistantCount);
                // No worker holds it, so it is not claimable until its provider answers, and a restart leaves it waiting.
                Assert.Null(await RunWorker.ClaimAsync(fixture.ConnectionString));
                await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
                Assert.Equal(("running", true), ((await ReadPauseAsync(fixture.ConnectionString, fixture.RunId)).Status,
                    (await ReadPauseAsync(fixture.ConnectionString, fixture.RunId)).Paused));

                down = false;
                var resumed = await ResumeAsync(fixture, harness, stored, ProviderTypes.LlamaCpp);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, resumed,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses);

                Assert.Equal(2 + ProviderTransientRetry.MaxRetries, bodies.Count);
                Assert.Single(bodies.Distinct());
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal(("succeeded", 2), (state.Status, state.AssistantCount));
                Assert.Equal((4L, 2L), (state.PromptTokens!.Value, state.CompletionTokens!.Value));
                Assert.False((await ReadPauseAsync(fixture.ConnectionString, fixture.RunId)).Paused);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ARunThatStartsWhileItsProviderIsDownWaitsWithTheOthersWithoutARequest()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                var (requests, down) = (0, true);
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    requests++;
                    return Task.FromResult(down ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        : Sse(HttpStatusCode.OK, TextStream("Recovered.")));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                Task ExecuteAsync(RunWorker.RunClaim claim) => ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client,
                    claim, providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteAsync(claim));
                var sent = requests;

                await CreateFixtureConversationRunAsync(fixture);
                var (_, late) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                Assert.NotEqual(claim.Id, late.Id);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteAsync(late));
                Assert.Equal(sent, requests);
                Assert.True((await ReadPauseAsync(fixture.ConnectionString, late.Id)).Paused);
                Assert.Equal((1, 2), (harness.Tracker.Current().Count, harness.Pauses.PausedCount));

                down = false;
                await harness.RecoverAsync(Live(stored));
                var resumed = new HashSet<Guid>();
                await TestWait.UntilAsync(async () =>
                {
                    if (await RunWorker.ClaimAsync(fixture.ConnectionString) is { } next) resumed.Add(next.Id);
                    return resumed.Count == 2;
                });
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AMidStreamDisconnectPausesWithThePartialAndARegeneratedTurnReplacesIt()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                var bodies = new List<string>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    return bodies.Count == 1
                        ? Sse(HttpStatusCode.OK, new BreakingStream(BrokenAfter(new { content = "Partial answer" })))
                        : Sse(HttpStatusCode.OK, TextStream("Partial answer, completed.", promptTokens: 9, completionTokens: 5));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                var time = new RetryDelayTimeProvider();
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, claim, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, timeProvider: time, pauses: harness.Pauses));

                // No quick retry after output; nothing of the interrupted turn is saved, it is kept for the resumed call.
                Assert.Single(bodies);
                Assert.Empty(time.Delays);
                Assert.Empty(await RunAssistantMessagesAsync(fixture.ConnectionString, fixture.RunId));
                var row = await ReadPauseAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new RunResumePartial { Content = "Partial answer" }, row.State!.Partial);

                // llama.cpp cannot continue it safely: the identical request regenerates the turn, which replaces the partial.
                var resumed = await ResumeAsync(fixture, harness, stored, ProviderTypes.LlamaCpp);
                Assert.Equal("Partial answer", resumed.Resume!.Partial!.Content);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, resumed,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, pauses: harness.Pauses);
                Assert.Equal(2, bodies.Count);
                Assert.Equal(bodies[0], bodies[1]);
                Assert.Equal(["Partial answer, completed."], await RunAssistantMessagesAsync(fixture.ConnectionString, fixture.RunId));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal(("succeeded", 9L, 5L), (state.Status, state.PromptTokens!.Value, state.CompletionTokens!.Value));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task VllmContinuesTheInterruptedReplySoTheMessageIsThePartialPlusTheContinuation()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                await SetProviderTypeAsync(fixture, ProviderTypes.Vllm);
                var requests = new List<JsonElement>();
                var refuseContinuation = false;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    if (requests.Count == 1)
                        return Sse(HttpStatusCode.OK, new BreakingStream(BrokenAfter(new { content = "The answer is" })));
                    if (body.RootElement.TryGetProperty("continue_final_message", out _) && refuseContinuation)
                        return new HttpResponseMessage(HttpStatusCode.BadRequest);
                    return Sse(HttpStatusCode.OK, TextStream(
                        body.RootElement.TryGetProperty("continue_final_message", out _) ? " forty-two." : "The answer is forty-two!",
                        promptTokens: 12, completionTokens: 3));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.Vllm, client);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.Vllm);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, claim, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, pauses: harness.Pauses));

                var resumed = await ResumeAsync(fixture, harness, stored, ProviderTypes.Vllm);
                using var subscription = harness.Broadcaster.Subscribe(fixture.UserId, fixture.ConversationId)!;
                Assert.True(harness.Broadcaster.Start(fixture.UserId, fixture.ConversationId, fixture.RunId));
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, resumed,
                    deltaBroadcaster: harness.Broadcaster, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, pauses: harness.Pauses);

                // The continuation: the same messages, then the partial as the open assistant turn, continued by vLLM.
                var original = RequestMessages(requests[0]);
                var continuation = RequestMessages(requests[1]);
                Assert.True(requests[1].GetProperty("continue_final_message").GetBoolean());
                Assert.False(requests[1].GetProperty("add_generation_prompt").GetBoolean());
                Assert.False(requests[0].TryGetProperty("continue_final_message", out _));
                Assert.Equal(original.Select(message => message.GetRawText()), continuation[..^1].Select(message => message.GetRawText()));
                Assert.Equal(("assistant", "The answer is"),
                    (continuation[^1].GetProperty("role").GetString(), continuation[^1].GetProperty("content").GetString()));
                // One message: the partial plus the continuation, never the partial twice.
                Assert.Equal(["The answer is forty-two."], await RunAssistantMessagesAsync(fixture.ConnectionString, fixture.RunId));
                var shown = new List<string>();
                while (subscription.Reader.TryRead(out var delta))
                    if (delta is { Text: { } text, Reasoning: false }) shown.Add(text);
                Assert.Equal("The answer is forty-two.", string.Concat(shown));
                Assert.Equal((12L, 3L), ((await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).PromptTokens!.Value,
                    (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).CompletionTokens!.Value));

                // A vLLM that refuses the continuation (HTTP 400) gets the identical original request instead.
                var queued = await QueueToolReplayContinuationAsync(fixture);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET provider_type='vllm' WHERE id=@id", queued);
                (requests, refuseContinuation) = ([], true);
                var (secondStored, second) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.Vllm);
                Assert.Equal(queued, second.Id);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, second, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, pauses: harness.Pauses));
                var resumedAgain = await ResumeAsync(fixture with { RunId = queued }, harness, secondStored, ProviderTypes.Vllm);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, resumedAgain,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, pauses: harness.Pauses);
                Assert.Equal(3, requests.Count);
                Assert.True(requests[1].TryGetProperty("continue_final_message", out _));
                Assert.Equal(requests[0].GetRawText(), requests[2].GetRawText());
                Assert.Equal(["The answer is forty-two!"], await RunAssistantMessagesAsync(fixture.ConnectionString, queued));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task InterruptedReasoningOrAHalfReceivedToolCallIsRegeneratedAndTheToolRunsOnce()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                await SetProviderTypeAsync(fixture, ProviderTypes.Vllm);
                var bodies = new List<string>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    return bodies.Count switch
                    {
                        // Reasoning only, then the provider goes away: vLLM can continue a reply, not a reasoning block.
                        1 => Sse(HttpStatusCode.OK, new BreakingStream(BrokenAfter(new { reasoning_content = "Let me think" }))),
                        // The regenerated turn starts a tool call, and the provider goes away again mid-call.
                        2 => Sse(HttpStatusCode.OK, new BreakingStream(BrokenAfter(new
                        {
                            reasoning_content = "Let me think",
                            tool_calls = new[] { new { index = 0, id = "call-1", type = "function", function = new { name = ExecTool.Name, arguments = "{\"comm" } } }
                        }))),
                        3 => Sse(HttpStatusCode.OK, ToolStream("call-1", ExecTool.Name, "{\"command\":\"printf once\"}", reasoningContent: "Let me think")),
                        _ => Sse(HttpStatusCode.OK, TextStream("Done."))
                    };
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.Vllm, client);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.Vllm);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    claim, providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime, pauses: harness.Pauses));
                Assert.Equal(new RunResumePartial { Reasoning = "Let me think" },
                    (await ReadPauseAsync(fixture.ConnectionString, fixture.RunId)).State!.Partial);

                var resumed = await ResumeAsync(fixture, harness, stored, ProviderTypes.Vllm);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    resumed, providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime, pauses: harness.Pauses));
                // Regenerated, not continued: the identical request. The half-received call never ran and nothing was saved.
                Assert.Equal(bodies[0], bodies[1]);
                Assert.DoesNotContain("continue_final_message", bodies[1], StringComparison.Ordinal);
                Assert.Equal(0, runtime.CallCount);
                Assert.Empty(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.True((await ReadPauseAsync(fixture.ConnectionString, fixture.RunId)).State!.Partial!.ToolCallStarted);

                var again = await ResumeAsync(fixture, harness, stored, ProviderTypes.Vllm);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, again,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime, pauses: harness.Pauses);
                Assert.Equal(bodies[0], bodies[2]);
                Assert.Equal(DoesNotContainContinuation(bodies[3]), bodies[3]);
                Assert.Equal(1, runtime.CallCount);
                Assert.Equal("succeeded", Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId)).Status);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task APreTurnProviderCallThatFindsTheProviderDownPausesBeforeAnythingIsSent()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                var requests = 0;
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    requests++;
                    return Task.FromResult(Sse(HttpStatusCode.OK, TextStream("After the outage.")));
                }));
                var (inner, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var executor = new UnreachableMetadataExecutor(inner);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                var paused = await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, claim, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, pauses: harness.Pauses));
                Assert.Equal("connection failure", paused.Outage.Failure);
                Assert.Equal(0, requests);
                var row = await ReadPauseAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal((1, 0), (row.State!.RunSequence, row.State.ProviderSteps));

                var resumed = await ResumeAsync(fixture, harness, stored, ProviderTypes.LlamaCpp);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, resumed,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, pauses: harness.Pauses);
                Assert.Equal(1, requests);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        public enum ForegroundCleanup { ImmediateProof, TransportRetry, DeferredProof, GenerationStop }

        [PostgreSqlTheory]
        [InlineData(ForegroundCleanup.ImmediateProof)]
        [InlineData(ForegroundCleanup.TransportRetry)]
        [InlineData(ForegroundCleanup.DeferredProof)]
        [InlineData(ForegroundCleanup.GenerationStop)]
        public async Task RunResumesInAFreshScopeOnlyAfterForegroundSettlement(ForegroundCleanup cleanup)
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            var allowProof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var settlement = new RunExecutionSettlement();
                var workspace = Workspace(fixture);
                var closeScopes = new List<Guid>();
                var runtime = new RecordingExecRuntime(workspace)
                {
                    CloseScopeOverride = (scope, token) =>
                    {
                        closeScopes.Add(scope);
                        return cleanup switch
                        {
                            ForegroundCleanup.TransportRetry when closeScopes.Count == 1 =>
                                Task.FromException(new TimeoutException("The close reply was lost.")),
                            ForegroundCleanup.DeferredProof => allowProof.Task.WaitAsync(token),
                            ForegroundCleanup.GenerationStop =>
                                Task.FromException(new InvalidOperationException("Browser descendant settlement is unconfirmed.")),
                            _ => Task.CompletedTask
                        };
                    }
                };
                var owners = new TestOwnerRuntimes(runtime);
                owners.Status = new(OwnerRuntimeStates.Ready, owners.Generation, null, null, false);
                var down = true;
                var sentAfterResume = false;
                var firstProviderCall = true;
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    if (firstProviderCall)
                    {
                        firstProviderCall = false;
                        return Task.FromResult(Sse(HttpStatusCode.OK, cleanup == ForegroundCleanup.ImmediateProof
                            ? ToolStream("before", ExecTool.Name, "{\"command\":\"printf before\"}")
                            : ToolStream("before", PlaywrightPageTool.Name, "{\"action\":\"open\",\"url\":\"about:blank\"}")));
                    }
                    if (down) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                    if (sentAfterResume) return Task.FromResult(Sse(HttpStatusCode.OK, TextStream("Done.")));
                    sentAfterResume = true;
                    return Task.FromResult(Sse(HttpStatusCode.OK, ToolStream("after", ExecTool.Name, "{\"command\":\"printf after\"}")));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = false;
                using var first = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => released.TrySetResult()));
                await using var retained = new RetainedExecRuntime(owners, first.Claim.OwnerUserId,
                    OwnerRuntimePurpose.Run, first.Identity.ForegroundScopeId);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    workspace, client, first.Claim, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, execRuntime: retained, timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses));
                await settlement.RetireAsync(first, token => RunWorker.CloseRunResourcesAsync(first.Claim, retained,
                    null, null, token, paused: true), TimeSpan.Zero, TestContext.Current.CancellationToken,
                    () => pending = true, () => { }, failure => RunWorker.SettleFailedCleanupAsync(fixture.ConnectionString,
                        settlement, owners, null, harness.Broadcaster, NullLogger.Instance, first.Claim, first,
                        retained.Generation, failure));
                first.Dispose(); // The original worker has exited, even when its cleanup is still owned.
                Guid[] expectedCloses = cleanup == ForegroundCleanup.TransportRetry
                    ? [first.Identity.ForegroundScopeId, first.Identity.ForegroundScopeId] : [first.Identity.ForegroundScopeId];
                Assert.Equal(expectedCloses, closeScopes);
                if (cleanup == ForegroundCleanup.ImmediateProof)
                {
                    Assert.Equal(first.Claim.Id, Assert.Single(runtime.CommandScopes));
                    Assert.Empty(runtime.PlaywrightCalls);
                }
                else
                {
                    Assert.Empty(runtime.CommandScopes);
                    Assert.Single(runtime.PlaywrightCalls);
                }
                Assert.Equal(cleanup == ForegroundCleanup.DeferredProof, pending);
                await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync(
                    ExecRootDescriptor.Agent(first.Claim.OwnerUserId, first.Claim.AgentId), first.Claim.Id, "true",
                    TimeSpan.FromSeconds(1), Guid.NewGuid(), TestContext.Current.CancellationToken));

                down = false;
                await harness.RecoverAsync(Live(first.Claim));
                var projected = ConversationReadModelsTests.ReadRecoveredProviderWait(fixture.RunId, fixture.UserId,
                    fixture.ConversationId, settlement);
                var resumedOwners = owners;
                if (cleanup is ForegroundCleanup.DeferredProof or ForegroundCleanup.GenerationStop)
                {
                    var paused = await ReadPauseAsync(fixture.ConnectionString, fixture.RunId);
                    Assert.True(paused.Resumable);
                    Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                    Assert.False(sentAfterResume);
                    if (cleanup == ForegroundCleanup.DeferredProof)
                    {
                        Assert.True(settlement.IsCleanupPending(fixture.UserId, fixture.ConversationId, fixture.RunId));
                        Assert.Equal("pending", projected.GetProperty("executionCleanup").GetString());
                        Assert.Equal(1, owners.LiveLeases);
                        allowProof.SetResult();
                    }
                    else
                    {
                        Assert.Equal(0, owners.LiveLeases);
                        Assert.True(settlement.IsGenerationQuarantined(fixture.UserId, fixture.ConversationId, fixture.RunId));
                        Assert.Equal("blocked", projected.GetProperty("executionCleanup").GetString());
                        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = fixture.ConnectionString }).Build();
                        using var jobs = new ExecJobCancellationCoordinator();
                        var recovery = new OwnerGenerationRecovery(new ExecJobRecovery(configuration, new ExecJobWakeSignal(),
                            harness.Broadcaster, jobs), settlement);
                        await recovery.OnGenerationStoppedAsync(fixture.UserId, Guid.NewGuid(), TestContext.Current.CancellationToken);
                        Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                        await recovery.OnGenerationStoppedAsync(fixture.UserId, owners.Generation, TestContext.Current.CancellationToken);
                        resumedOwners = new TestOwnerRuntimes(new RecordingExecRuntime(workspace));
                    }
                }
                else Assert.False(projected.TryGetProperty("executionCleanup", out _));
                await released.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.False(settlement.IsCleanupPending(fixture.UserId, fixture.ConversationId, fixture.RunId));
                Assert.False(settlement.IsGenerationQuarantined(fixture.UserId, fixture.ConversationId, fixture.RunId));
                using var resumed = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(first.Claim.Id, resumed.Claim.Id);
                Assert.NotNull(resumed.Claim.Resume);
                Assert.NotEqual(first.Identity.ForegroundScopeId, resumed.Identity.ForegroundScopeId);
                Assert.Equal(resumed.Identity.ForegroundScopeId, settlement.ForegroundScopeId(fixture.ConversationId, resumed.Claim.Id));
                await using var resumedRuntime = new RetainedExecRuntime(resumedOwners, resumed.Claim.OwnerUserId,
                    OwnerRuntimePurpose.Run, resumed.Identity.ForegroundScopeId);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, resumed.Claim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: resumedRuntime, pauses: harness.Pauses);
                var commands = Assert.IsType<RecordingExecRuntime>(resumedOwners.Runtime).CommandScopes;
                Assert.Equal(cleanup == ForegroundCleanup.ImmediateProof
                    ? [first.Identity.ForegroundScopeId, resumed.Identity.ForegroundScopeId]
                    : new[] { resumed.Identity.ForegroundScopeId }, commands);
                if (cleanup != ForegroundCleanup.ImmediateProof)
                    Assert.Single(runtime.PlaywrightCalls);
                if (cleanup == ForegroundCleanup.GenerationStop)
                    Assert.Empty(runtime.CommandScopes);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                Assert.Equal(2, (await ReadToolExecutions(fixture.ConnectionString, fixture.RunId)).Length);
            }
            finally
            {
                allowProof.TrySetResult();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task APausedRunKeepsItsCompletedToolGroupsCountersAndUsageAcrossARestart()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            var fixture = await CreateFixture(schemaConnectionString: schema.ConnectionString);
            var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                var bodies = new List<string>();
                var down = false;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    if (bodies.Count == 1)
                        return Sse(HttpStatusCode.OK, ToolStream("call-a", ExecTool.Name, "{\"command\":\"printf a\"}", promptTokens: 10, completionTokens: 4));
                    if (down) return new HttpResponseMessage(HttpStatusCode.BadGateway);
                    return Sse(HttpStatusCode.OK, TextStream("All done.", promptTokens: 20, completionTokens: 3));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                down = true;
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    claim, providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime, timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses));
                Assert.Equal(1, runtime.CallCount);
                var paused = (await ReadPauseAsync(fixture.ConnectionString, fixture.RunId)).State!;
                Assert.Equal((1, 1), (paused.ToolSequence, paused.ProviderSteps));
                Assert.Equal((10L, 4L), (paused.Usage.Prompt, paused.Usage.Completion));

                // The server restarts: startup recovery leaves the paused run alone, and the new process restores its outage
                // with the recorded schedule and keeps waiting.
                await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
                Assert.Equal("running", (await ReadPauseAsync(fixture.ConnectionString, fixture.RunId)).Status);
                var recordedOutage = harness.Tracker.Get(stored.ProviderId)!;
                await harness.DisposeAsync();
                harness = new PauseHarness(fixture.ConnectionString);
                await harness.Pauses.RecoverAsync(TestContext.Current.CancellationToken);
                Assert.Equal(1, harness.Pauses.PausedCount);
                var restored = harness.Tracker.Get(stored.ProviderId)!;
                Assert.Equal((recordedOutage.FailedAttempts, recordedOutage.Failure), (restored.FailedAttempts, restored.Failure));
                Assert.Equal(recordedOutage.NextAttemptAt, restored.NextAttemptAt, TimeSpan.FromMilliseconds(1));
                Assert.Null(await RunWorker.ClaimAsync(fixture.ConnectionString));

                down = false;
                var resumed = await ResumeAsync(fixture, harness, stored, ProviderTypes.LlamaCpp);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, resumed,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime, pauses: harness.Pauses);
                // The tool ran once; the resumed request is the one that failed; usage adds the final call only once.
                Assert.Equal(1, runtime.CallCount);
                Assert.Equal(bodies[1], bodies[^1]);
                Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal(("succeeded", 30L, 7L), (state.Status, state.PromptTokens!.Value, state.CompletionTokens!.Value));
                Assert.Equal(["All done."], await RunAssistantMessagesAsync(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await harness.DisposeAsync();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // The reconciler wakes at every probe of the outage, so it can pass while another run's pause is being committed.
        [PostgreSqlFact]
        public async Task APauseBeingCommittedIsNotTakenForOneThatEnded()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                var settled = new List<Guid>();
                harness.Pauses.DetachedSettlement = (run, _) => { settled.Add(run.Id); return Task.CompletedTask; };
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                Task<ProviderOutageSnapshot> pausing;
                await using (var held = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
                {
                    await using (var hold = new NpgsqlCommand("SELECT id FROM runs WHERE id=@id FOR UPDATE", connection, held))
                    {
                        hold.Parameters.AddWithValue("id", fixture.RunId);
                        await hold.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                    }
                    pausing = harness.Pauses.PauseAsync(fixture.ConnectionString, claim, Live(stored) with { Type = ProviderTypes.LlamaCpp },
                        new(ProviderTransientRetry.FailureKind.Connection, null, null),
                        new RunResumeState(), TestContext.Current.CancellationToken);
                    for (var attempt = 0; harness.Pauses.PausedCount == 0 && !pausing.IsCompleted && attempt < 500; attempt++)
                        await Task.Delay(10, TestContext.Current.CancellationToken);
                    if (pausing.IsCompleted) await pausing;
                    await harness.Pauses.ReconcileAsync(TestContext.Current.CancellationToken);
                    Assert.Equal(1, harness.Pauses.PausedCount);
                    await held.RollbackAsync(TestContext.Current.CancellationToken);
                }
                await pausing;
                Assert.True((await ReadPauseAsync(fixture.ConnectionString, fixture.RunId)).Paused);

                await ExecuteAsync(fixture.ConnectionString,
                    "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@id", fixture.RunId);
                // An end that could not be settled is settled by the next pass.
                var settle = harness.Pauses.DetachedSettlement;
                harness.Pauses.DetachedSettlement = (_, _) => Task.FromException(new TimeoutException());
                await Assert.ThrowsAsync<TimeoutException>(() => harness.Pauses.ReconcileAsync(TestContext.Current.CancellationToken));
                harness.Pauses.DetachedSettlement = settle;
                await harness.Pauses.ReconcileAsync(TestContext.Current.CancellationToken);
                await harness.Pauses.ReconcileAsync(TestContext.Current.CancellationToken);
                Assert.Equal([fixture.RunId], settled);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // While one pass settles its runs, a run can be claimed and pause again. What the pass read before is not about that pause.
        [PostgreSqlFact]
        public async Task ARunThatPausesAgainDuringAPassStaysKnownAsPaused()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                await CreateFixtureConversationRunAsync(fixture);
                var claims = new[] { await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp),
                    await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp) };
                async Task PauseBothAsync()
                {
                    foreach (var (stored, claim) in claims)
                        await harness.Pauses.PauseAsync(fixture.ConnectionString, claim, Live(stored) with { Type = ProviderTypes.LlamaCpp },
                            new(ProviderTransientRetry.FailureKind.Connection, null, null),
                            new RunResumeState(), TestContext.Current.CancellationToken);
                }
                await PauseBothAsync();
                // Claimed again, as the claim itself leaves the rows.
                foreach (var (stored, _) in claims)
                    await ExecuteAsync(fixture.ConnectionString,
                        "UPDATE runs SET provider_wait_since=NULL, provider_wait_resume_at=NULL, provider_wait_state=NULL WHERE id=@id", stored.Id);
                harness.Pauses.AddNoticeListener(new FirstPauseEnd(PauseBothAsync));
                await harness.Pauses.ReconcileAsync(TestContext.Current.CancellationToken);
                Assert.Equal(2, harness.Pauses.PausedCount);
                foreach (var (stored, _) in claims)
                    Assert.True((await ReadPauseAsync(fixture.ConnectionString, stored.Id)).Paused);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        private sealed class FirstPauseEnd(Func<Task> action) : IProviderOutageListener, IProviderPauseEndListener
        {
            private int _ended;
            public void PauseEnded()
            {
                if (Interlocked.Exchange(ref _ended, 1) == 0) Task.Run(action).GetAwaiter().GetResult();
            }
            public Task OutageChangedAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task ProviderRecoveredAsync(Guid providerId, ProviderConfig live, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task ProviderGoneAsync(Guid providerId, string reason, CancellationToken cancellationToken) => Task.CompletedTask;
        }

        [PostgreSqlFact]
        public async Task CancellingAPausedRunEndsItWithoutAWorkerAndAProviderThatGoesAwayFailsItCleanly()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    Sse(HttpStatusCode.OK, new BreakingStream(BrokenAfter(new { content = "Half a reply" }))))));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var settled = new List<Guid>();
                harness.Pauses.DetachedSettlement = (run, _) => { settled.Add(run.Id); return Task.CompletedTask; };
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, claim, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, pauses: harness.Pauses));

                // Cancel (the shared transition every Stop, cancel and voice stop word uses): the pause ends with the run.
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                    Assert.NotNull(await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction, fixture.UserId,
                        fixture.RunId, TestContext.Current.CancellationToken));
                    await transaction.CommitAsync(TestContext.Current.CancellationToken);
                }
                harness.Cancellations.Cancel(fixture.RunId);
                await harness.Pauses.ReconcileAsync(TestContext.Current.CancellationToken);
                var row = await ReadPauseAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(("cancelled", false, (RunResumeState?)null), (row.Status, row.Paused, row.State));
                Assert.Equal([fixture.RunId], settled);
                Assert.Equal(0, harness.Pauses.PausedCount);
                // The reply that was on the screen while the run waited stays in the conversation.
                Assert.Equal(["Half a reply"], await RunAssistantMessagesAsync(fixture.ConnectionString, fixture.RunId));
                await harness.RecoverAsync(Live(stored));

                // Authority can end without leaving 'running' (a scheduled run's cancellation, an ended subagent parent, a
                // disabled account): reconcile makes such a paused run claimable so its worker ends it as usual.
                var lost = await QueueToolReplayContinuationAsync(fixture);
                var (_, lostClaim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                Assert.Equal(lost, lostClaim.Id);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, lostClaim, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, pauses: harness.Pauses));
                await ExecuteAsync(fixture.ConnectionString, "UPDATE users SET state='disabled' WHERE id=@id", fixture.UserId);
                await harness.Pauses.ReconcileAsync(TestContext.Current.CancellationToken);
                Assert.True((await ReadPauseAsync(fixture.ConnectionString, lost)).Resumable);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE users SET state='active' WHERE id=@id", fixture.UserId);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@id", lost);
                await harness.RecoverAsync(Live(stored));

                // A provider disabled while a run waits for it: the run ends with a clear failure and its partial output saved.
                var queued = await QueueToolReplayContinuationAsync(fixture);
                var (secondStored, second) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, second, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, pauses: harness.Pauses));
                await harness.Pauses.ProviderGoneAsync(secondStored.ProviderId,
                    "The provider was disabled or removed while this run waited for it.", TestContext.Current.CancellationToken);
                var (_, ending) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                Assert.Equal(queued, ending.Id);
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, ending, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, pauses: harness.Pauses));
                Assert.Equal("The provider was disabled or removed while this run waited for it.", failure.Message);
                Assert.Equal(["Half a reply"], await RunAssistantMessagesAsync(fixture.ConnectionString, queued));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AnEditedProviderResumesItsPausedRunsOnTheNewAddressAndAnotherModelEndsThem()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    Workspace(fixture), client, claim, providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerDisplayName: label, timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses));

                var moved = Live(stored) with { BaseUrl = new Uri("http://moved.invalid/prefix/"), RequestTimeout = TimeSpan.FromSeconds(77) };
                await harness.Pauses.ProviderRecoveredAsync(stored.ProviderId, moved, TestContext.Current.CancellationToken);
                var resumed = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal((new Uri("http://moved.invalid/prefix/"), TimeSpan.FromSeconds(77), stored.ProviderModel),
                    (resumed.ProviderBaseUrl, resumed.ProviderRequestTimeout, resumed.ProviderModel));
                Assert.Null(resumed.Resume!.Failure);
                await ExecuteAsync(fixture.ConnectionString,
                    "UPDATE runs SET provider_wait_since=clock_timestamp(), provider_wait_state='{\"v\":1}'::jsonb WHERE id=@id", fixture.RunId);
                await harness.Pauses.ProviderRecoveredAsync(stored.ProviderId, Live(stored) with { Model = "another-model" },
                    TestContext.Current.CancellationToken);
                var ended = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal(stored.ProviderModel, ended.ProviderModel);
                Assert.Contains("now serves another model", ended.Resume!.Failure, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ManyRunsPausedOnOneProviderShareItsOutageAndResumeSpreadOldestFirst()
        {
            await using var schema = new PrivatePostgresSchema();
            await schema.InitializeAsync();
            var fixture = await CreateFixture(schemaConnectionString: schema.ConnectionString);
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new(TimeSpan.FromSeconds(120)) }
                })));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var runs = new List<Guid>();
                RunWorker.RunClaim? stored = null;
                for (var index = 0; index < 3; index++)
                {
                    if (index > 0) await CreateFixtureConversationRunAsync(fixture);
                    var (claimStored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                    stored ??= claimStored;
                    runs.Add(claim.Id);
                    var paused = await Assert.ThrowsAsync<RunPausedException>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                        Workspace(fixture with { ConversationId = claim.ConversationId, RunId = claim.Id }), client, claim,
                        providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                        timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses));
                    // A Retry-After beyond the quick-retry cap ends quick retries at once; the outage honours it.
                    Assert.Equal("HTTP 429", paused.Outage.Failure);
                }
                Assert.Single(harness.Tracker.Current());
                Assert.Equal(3, harness.Pauses.PausedCount);

                await harness.Pauses.ProviderRecoveredAsync(stored!.ProviderId, Live(stored), TestContext.Current.CancellationToken);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand(
                    "SELECT id, provider_wait_resume_at FROM runs WHERE id = ANY(@ids) ORDER BY provider_wait_resume_at", connection);
                command.Parameters.AddWithValue("ids", runs.ToArray());
                var resumeAt = new List<(Guid, DateTime)>();
                await using (var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
                    while (await reader.ReadAsync(TestContext.Current.CancellationToken)) resumeAt.Add((reader.GetGuid(0), reader.GetDateTime(1)));
                Assert.Equal(runs, resumeAt.Select(item => item.Item1));
                Assert.True(resumeAt[1].Item2 - resumeAt[0].Item2 >= TimeSpan.FromMilliseconds(240));
                Assert.True(resumeAt[2].Item2 - resumeAt[1].Item2 >= TimeSpan.FromMilliseconds(240));
                await Task.Delay(ProviderOutageSchedule.ResumeStep * 3, TestContext.Current.CancellationToken);
                foreach (var expected in runs)
                    Assert.Equal(expected, (await RunWorker.ClaimAsync(fixture.ConnectionString))!.Id);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task FailuresThatAreNotOutagesStillFailWithPausingAvailable()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                var response = (Func<HttpResponseMessage>)(() => new HttpResponseMessage(HttpStatusCode.BadRequest));
                var requests = 0;
                using var client = new HttpClient(new CancellableStubHandler(async (_, token) =>
                {
                    requests++;
                    var made = response();
                    if (made.StatusCode == HttpStatusCode.RequestTimeout) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return made;
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var cases = new (Func<HttpResponseMessage> Response, Type Expected)[]
                {
                    (() => new HttpResponseMessage(HttpStatusCode.BadRequest), typeof(ProviderHttpStatusException)),
                    (() => new HttpResponseMessage(HttpStatusCode.Unauthorized), typeof(ProviderHttpStatusException)),
                    (() => new HttpResponseMessage(HttpStatusCode.NotFound), typeof(ProviderHttpStatusException)),
                    // The provider's own stream error event, after output.
                    (() => Sse(HttpStatusCode.OK, BrokenAfter(new { content = "Partial" }) + "data: {\"error\":{\"message\":\"model crashed\"}}\n\ndata: [DONE]\n\n"),
                        typeof(OpenAiChatStreamParser.ProviderStreamErrorException)),
                    // A stream that stalls after output: a timeout is not an outage.
                    (() => Sse(HttpStatusCode.OK, new StallingStream(BrokenAfter(new { content = "Stalled" }))),
                        typeof(OpenAiChatStreamParser.ProviderStreamCanceledException)),
                };
                var first = true;
                foreach (var (made, expected) in cases)
                {
                    var runId = first ? fixture.RunId : await QueueToolReplayContinuationAsync(fixture);
                    first = false;
                    (response, requests) = (made, 0);
                    var (_, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                    Assert.Equal(runId, claim.Id);
                    var failure = await Assert.ThrowsAnyAsync<Exception>(() => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                        Workspace(fixture), client, claim with { ProviderRequestTimeout = TimeSpan.FromMilliseconds(500) },
                        providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                        timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses));
                    Assert.IsType(expected, failure);
                    Assert.Equal(1, requests);
                    Assert.False((await ReadPauseAsync(fixture.ConnectionString, runId)).Paused);
                    await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='failed', completed_at=clock_timestamp() WHERE id=@id", runId);
                }
                Assert.Empty(harness.Tracker.Current());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
