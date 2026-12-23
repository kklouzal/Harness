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

                // Another reasoning effort is another window: its requests have no note.
                context = await RunWorker.LoadContextAsync(fixture.ConnectionString, stored with { ProviderReasoningEffort = "high" }, token);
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
