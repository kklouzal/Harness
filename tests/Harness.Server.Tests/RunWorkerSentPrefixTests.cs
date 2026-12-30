using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Every request of a run starts with exactly the messages and tools of the one before it, so a provider's cached prefix
// covers all of it, the last reply included (docs/execution.md, docs/context.md). Only a compaction and a media release change
// what was sent.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static void AssertEachStartsWithTheOneBefore(IReadOnlyList<string> bodies)
    {
        static (string[] Messages, string Tools) Read(string body)
        {
            using var json = JsonDocument.Parse(body);
            return (json.RootElement.GetProperty("messages").EnumerateArray().Select(message => message.GetRawText()).ToArray(),
                json.RootElement.GetProperty("tools").GetRawText());
        }
        var requests = bodies.Select(Read).ToArray();
        for (var index = 1; index < requests.Length; index++)
        {
            var (sent, tools) = requests[index - 1];
            Assert.True(requests[index].Messages.Length >= sent.Length, $"Request {index} has fewer messages than the one before it.");
            Assert.Equal(sent, requests[index].Messages[..sent.Length]);
            Assert.Equal(tools, requests[index].Tools);
        }
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerSentPrefixCases
    {
        // Two pressure notes, each on the request after its reading; a quick retry, a pause with a resumed run (which rebuilds
        // everything from the database), and the conversation's next run.
        [PostgreSqlFact]
        public async Task NotesStayWhereTheyWereSentAcrossARetryAResumedRunAndTheNextRun()
        {
            var token = TestContext.Current.CancellationToken;
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                var bodies = new List<string>();
                var failures = 0;
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace) { Pressure = new(3_600_000_000, 4_294_967_296, 1, 65, 1) };
                var calls = 0;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    if (failures > 0)
                    {
                        failures--;
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }
                    calls++;
                    switch (calls)
                    {
                        case 1: failures = 1; break; // The request with the first note is retried once.
                        case 2: // The request with the second note fails until the run pauses.
                            failures = 1 + ProviderTransientRetry.MaxRetries;
                            runtime.Pressure = new(3_700_000_000, 4_294_967_296, 2, 80, 1);
                            break;
                    }
                    return Sse(HttpStatusCode.OK, calls is 4 or 5 ? TextStream("Done.")
                        : ToolStream($"call-{calls}", ExecTool.Name, $"{{\"command\":\"printf {calls}\"}}"));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var owners = new TestOwnerRuntimes(runtime);
                Task ExecuteAsync(RunWorker.RunClaim claim) => ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    runtimeContextStatusService: new RuntimeContextStatusService(), providerRuntimeSystemMessage: new RuntimeStatusCapability(true),
                    execRuntime: runtime, ownerRuntimes: owners, timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses);

                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteAsync(claim));
                Assert.Equal(4 + ProviderTransientRetry.MaxRetries, bodies.Count);
                runtime.Pressure = null;
                await ExecuteAsync(await ResumeAsync(fixture, harness, stored, ProviderTypes.LlamaCpp));

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(token);
                await using (var next = new NpgsqlCommand("""
                    INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'And then?');
                    """, connection))
                {
                    next.Parameters.AddWithValue("run", Guid.NewGuid());
                    next.Parameters.AddWithValue("owner", fixture.UserId);
                    next.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await next.ExecuteNonQueryAsync(token);
                }
                await ExecuteAsync((await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp)).Executed);

                Assert.Equal(7 + ProviderTransientRetry.MaxRetries, bodies.Count);
                AssertEachStartsWithTheOneBefore(bodies);
                Assert.Equal([0, 1, 1, .. Enumerable.Repeat(2, bodies.Count - 3)],
                    bodies.Select(body => body.Split(ExecutionPressureNotice.NoteKey).Length - 1));
                Assert.Contains(ExecutionPressureNotice.ReadingPrefix, bodies[^1], StringComparison.Ordinal);

                // The stored results have no note, and the transcript view lists each note once, however often it was sent.
                Assert.DoesNotContain(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId),
                    tool => tool.ProviderResultContent!.Contains(ExecutionPressureNotice.NoteKey, StringComparison.Ordinal));
                Assert.Equal(["MemoryAndCpuPressure", "MemoryPressure"], await NotesAsync("SELECT kind FROM tool_result_notes ORDER BY created_at"));
                Assert.Equal(["tool_addition", "tool_addition"], await NotesAsync(
                    $"SELECT kind FROM context_injections WHERE label='Tool result: {ExecutionPressureNotice.NoteKey}'"));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }

            async Task<string[]> NotesAsync(string sql)
            {
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand(sql, connection);
                var rows = new List<string>();
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) rows.Add(reader.GetString(0));
                return [.. rows];
            }
        }

        // The skill fits only when the provider is back: the run's input and its finished step were answered before, so it
        // follows them instead of going in front of the input.
        [PostgreSqlFact]
        public async Task ASkillChosenWhenAPausedRunResumesFollowsWhatWasSent()
        {
            var token = TestContext.Current.CancellationToken;
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                await ExecuteAsync(fixture.ConnectionString, "UPDATE messages SET content=@value WHERE run_id=@id", fixture.RunId, "Validate a zebra archive.");
                var skills = new SkillStore(fixture.ConnectionString);
                await skills.SetModeAsync(fixture.UserId, SkillMode.Active, token);
                var workspace = Workspace(fixture);
                var bodies = new List<string>();
                var providerUp = true;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    if (!providerUp) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    providerUp = false;
                    return Sse(HttpStatusCode.OK, bodies.Count == 1 ? ToolStream("call-1", ExecTool.Name, "{\"command\":\"printf 1\"}") : TextStream("Done."));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                Task ExecuteRunAsync(RunWorker.RunClaim claim) => RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, workspace, claim, executor,
                    metrics, ProviderCapabilities.DeferredToolExecution, null, token, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                    providerDisplayName: label, execRuntime: new RecordingExecRuntime(workspace), timeProvider: new RetryDelayTimeProvider(),
                    pauses: harness.Pauses, skillStore: skills);

                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await Assert.ThrowsAsync<RunPausedException>(() => ExecuteRunAsync(claim));
                await skills.CreateUserSkillAsync(fixture.UserId, SkillContractTests.Example, token);
                providerUp = true;
                await ExecuteRunAsync(await ResumeAsync(fixture, harness, stored, ProviderTypes.LlamaCpp));

                Assert.DoesNotContain("Check zebra archive members safely.", string.Concat(bodies[..^1]), StringComparison.Ordinal);
                Assert.Contains("Check zebra archive members safely.", bodies[^1], StringComparison.Ordinal);
                AssertEachStartsWithTheOneBefore(bodies);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Whatever arrives while a run works, in any order and several at once: every request starts with the one before it, and
        // the prompt rebuilt from the database at that moment is the one being sent. Runs end, fail, reach their step limit and
        // pause for their provider (which rebuilds the prompt) as the seed decides.
        [PostgreSqlTheory]
        [InlineData(1, ProviderTypes.LlamaCpp)]
        [InlineData(2, ProviderTypes.TensorFold)]
        [InlineData(3, ProviderTypes.Vllm)]
        public async Task EveryPromptIsTheOneBeforeItPlusWhatArrivedInAnyOrder(int seed, string providerType)
        {
            var token = TestContext.Current.CancellationToken;
            var random = new Random(seed);
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            try
            {
                string[] pieces = ["🙂", "é", "e\u0301", "\n", "\n\n", "\r\n", " ", "\t", "漢字", "𝔘", "ready", "[User steering follow-up]\n",
                    "\n\n[Harness attachments]\n", "[Harness event delivered between provider calls]\n", "\u2028", "</tool_response>"];
                string Text() => "x" + string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => pieces[random.Next(pieces.Length)])) + "y";
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var notifications = new UserNotificationBroadcaster();
                using var cancellation = new RunCancellationCoordinator();
                using var wakeSignal = new ConversationWakeSignal();
                var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), wakeSignal);
                var workspace = Workspace(fixture);
                RunWorker.RunClaim? stored = null;
                RunSteeringService? steering = null;
                var arrived = 0;

                Task WakeAsync() => ExecuteAsync(fixture.ConnectionString, """
                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                    SELECT gen_random_uuid(),owner_user_id,conversation_id,'runtime',gen_random_uuid(),@value,clock_timestamp()-interval '1 second'
                    FROM runs WHERE id=@id;
                    """, stored!.Id, Text());
                async Task ArriveAsync()
                {
                    for (var count = random.Next(0, 4); count > 0; count--)
                    {
                        arrived++;
                        if (random.Next(2) == 0) await WakeAsync();
                        else await steering!.ApplyAsync(fixture.UserId, stored!.Id, $"request-{arrived}", Text(), token);
                    }
                }

                var runtime = new RecordingExecRuntime(workspace)
                {
                    ExecutionOverride = async execution =>
                    {
                        await ArriveAsync();
                        return await ExecTool.ExecuteAsync("printf x", workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                            TimeSpan.FromSeconds(10), execution, Guid.NewGuid());
                    }
                };
                var bodies = new List<string>();
                var compared = new List<(string[] Rebuilt, string[] Sent)>();
                var (steps, failures, calls) = (0, 0, 0);
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    using var body = JsonDocument.Parse(bodies[^1]);
                    var rebuilt = await RunWorker.LoadContextAsync(fixture.ConnectionString, stored!, token);
                    // Compared below: a failure here would only fail the run.
                    compared.Add(([.. rebuilt.Messages.Select(message => message.Content ?? "")], [.. RequestMessages(body.RootElement)
                        .Select(message => message.GetProperty("content") is { ValueKind: JsonValueKind.String } content ? content.GetString()! : "")]));
                    if (failures > 0)
                    {
                        failures--;
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }
                    if (random.Next(4) == 0) failures = random.Next(2) == 0 ? 1 : 1 + ProviderTransientRetry.MaxRetries;
                    if (--steps <= 0) return Sse(HttpStatusCode.OK, TextStream("Done " + Text()));
                    switch (random.Next(5))
                    {
                        case 0: return Sse(HttpStatusCode.OK, LengthStream("Cut " + Text()));
                        case 1:
                            return Sse(HttpStatusCode.OK, TextStream(TextualToolCallTests.DsmlReply));
                        case 2:
                            return Sse(HttpStatusCode.OK, ToolStream($"call-{++calls}", ExecTool.Name, "{\"command\":\"printf one\"}",
                                assistantContent: Text()));
                        default:
                            return Sse(HttpStatusCode.OK, ToolCallsStream(Enumerable.Range(0, random.Next(1, 4)).Select(index => new
                            {
                                index,
                                id = $"call-{++calls}",
                                type = "function",
                                function = new { name = ExecTool.Name, arguments = "{\"command\":\"printf many\"}" }
                            })));
                    }
                }));
                steering = SteeringService(fixture, client, broadcaster, notifications, cancellation);
                var (executor, metrics, label) = TextualCallProvider(providerType, client);

                for (var run = 0; run < 5; run++)
                {
                    // A follow-up that a run could not take any more has started the next one.
                    if (run > 0 && !await SchemaVersionFivePostgreSqlTests.ScalarAsync<bool>(fixture.ConnectionString,
                            "SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=@id AND status='queued')", ("id", fixture.ConversationId)))
                        await QueueToolReplayContinuationAsync(fixture);
                    if (random.Next(2) == 0) await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET step_limit=@value WHERE conversation_id=@id AND status='queued'",
                        fixture.ConversationId, random.Next(1, 5));
                    steps = random.Next(2, 9);
                    (stored, var claim) = await ClaimStoredAsync(fixture.ConnectionString, providerType);
                    // Notices that waited for the next turn are part of its input.
                    for (var count = random.Next(0, 3); count > 0; count--) await WakeAsync();
                    while (true)
                        try
                        {
                            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim, providerTurnExecutor: executor,
                                providerPromptMetrics: metrics, providerDisplayName: label, execRuntime: runtime, conversationWakeStore: wakes,
                                timeProvider: new RetryDelayTimeProvider(), pauses: harness.Pauses);
                            break;
                        }
                        catch (RunPausedException)
                        {
                            await ArriveAsync();
                            claim = await ResumeAsync(fixture, harness, stored, providerType);
                        }
                        catch (Exception)
                        {
                            // A step limit or a third cut reply ends the run, as RunWorker records it.
                            await ExecuteAsync(fixture.ConnectionString,
                                "UPDATE runs SET status='failed',completed_at=clock_timestamp(),error='limit' WHERE id=@id", stored.Id);
                            break;
                        }
                }
                Assert.All(compared, request => Assert.Equal(request.Rebuilt, request.Sent));
                AssertEachStartsWithTheOneBefore(bodies);
                Assert.InRange(arrived, 5, int.MaxValue);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ANoteIsRecordedOncePerResultAndEndsWithItsWindow()
        {
            var token = TestContext.Current.CancellationToken;
            var fixture = await CreateFixture();
            try
            {
                var requests = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(Sse(HttpStatusCode.OK, ++requests == 1
                    ? ToolStream("call", ExecTool.Name, "{\"command\":\"printf one\"}") : TextStream("Done.")))));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var (stored, claim) = await ClaimStoredAsync(fixture.ConnectionString, ProviderTypes.LlamaCpp);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='running',completed_at=NULL WHERE id=@id", fixture.RunId);
                var context = await RunWorker.LoadContextAsync(fixture.ConnectionString, stored, token);
                var tool = Assert.Single(context.DurableTools).Id;
                Task<bool> RecordAsync(string window) => ToolResultNotes.RecordAsync(fixture.ConnectionString, stored, context.ScopeId, window,
                    tool, ToolResultNoteKind.CpuPressure, "Busy.", token);
                Assert.True(await RecordAsync(context.StatusWindow));
                Assert.False(await RecordAsync(context.StatusWindow));

                context = await RunWorker.LoadContextAsync(fixture.ConnectionString, stored, token);
                Assert.Equal([ToolResultNoteKind.CpuPressure], ToolResultNotes.SentBy(stored.Id, context.Frames));
                Assert.Empty(ToolResultNotes.SentBy(Guid.NewGuid(), context.Frames));
                Assert.Contains("\"harness_execution_pressure\":\"Busy.\"",
                    context.Messages.Single(message => message.SourceMessageId == tool).Content, StringComparison.Ordinal);

                // Another reasoning effort sends the same messages; another model is another window, whose requests have no note.
                context = await RunWorker.LoadContextAsync(fixture.ConnectionString, stored with { ProviderReasoningEffort = "high" }, token);
                Assert.Single(ToolResultNotes.SentBy(stored.Id, context.Frames));
                context = await RunWorker.LoadContextAsync(fixture.ConnectionString, stored with { ProviderModel = "other-model" }, token);
                Assert.Empty(ToolResultNotes.SentBy(stored.Id, context.Frames));
                Assert.DoesNotContain("Busy.", context.Messages.Single(message => message.SourceMessageId == tool).Content, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [Fact]
        public async Task EachPressureSubjectHasABoundPerRunAndWindow()
        {
            var runtime = new RecordingExecRuntime(TestWorkspaces.Create(Path.GetTempPath())) { Pressure = new(3_600_000_000, 4_294_967_296, 1, 65, 1) };
            var notice = new ExecutionPressureNotice(new TestOwnerRuntimes(runtime), Guid.NewGuid());
            async Task<ToolResultNoteKind?> ReadAsync(params ToolResultNoteKind[] sent) =>
                (await notice.ReadAsync(sent, TestContext.Current.CancellationToken))?.Kind;
            static ToolResultNoteKind[] Full(ToolResultNoteKind kind) => [.. Enumerable.Repeat(kind, ExecutionPressureNotice.MaximumNotesPerSubject)];

            Assert.Equal(ToolResultNoteKind.MemoryAndCpuPressure, await ReadAsync());
            Assert.Equal(ToolResultNoteKind.MemoryPressure, await ReadAsync(Full(ToolResultNoteKind.CpuPressure)));
            Assert.Equal(ToolResultNoteKind.CpuPressure, await ReadAsync(Full(ToolResultNoteKind.MemoryPressure)));
            Assert.Null(await ReadAsync(Full(ToolResultNoteKind.MemoryAndCpuPressure)));
            Assert.Equal(ToolResultNoteKind.MemoryAndCpuPressure, await ReadAsync(Full(ToolResultNoteKind.LeadReminder)));
        }
    }
}
