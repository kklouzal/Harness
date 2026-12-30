using System.Net;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The user's number of subagents through the real run loop (SubagentNumber): the recorded requests show that a change during a
// conversation adds a notice at the next turn's input and leaves everything that was sent before as it was.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerSubagentNumberCases
    {
        private const string Notice = "[Harness subagents]";

        private static Task SetAsync(Fixture fixture, int? number) => ExecuteAsync(fixture.ConnectionString,
            $"UPDATE conversations SET subagent_number={(number is { } value ? value.ToString() : "NULL")} WHERE id=@id", fixture.ConversationId);

        // The messages the request has beyond those of the one before it, as one text.
        private static string Added(IReadOnlyList<string> bodies)
        {
            static string[] Contents(string body)
            {
                using var json = JsonDocument.Parse(body);
                return [.. json.RootElement.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("content").ToString())];
            }
            return string.Join("\n---\n", Contents(bodies[^1])[(bodies.Count == 1 ? 0 : Contents(bodies[^2]).Length)..]);
        }

        [PostgreSqlFact]
        public async Task ANewNumberReachesACodingLeadAtItsNextTurnAndTheSentPrefixStays()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            try
            {
                using var rig = await CodingRigAsync(fixture);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE agents SET subagent_number=3 WHERE id=@id", fixture.AgentId);
                var bodies = new List<string>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    return Sse(HttpStatusCode.OK, TextStream("Done."));
                }));
                async Task<string> TurnAsync(string? input)
                {
                    if (input is not null) await QueueRunAsync(fixture, input);
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, rig.Workspaces, client, claim,
                        providerContextService: CreateProviderContextService(contextMaximum: 65_536), execRuntime: rig.Runtime,
                        executionRoots: rig.Roots, coding: rig.Hooks, runtimeContextStatusService: new RuntimeContextStatusService(),
                        providerRuntimeSystemMessage: new RuntimeStatusCapability(true));
                    return Added(bodies);
                }

                // The window begins with the agent's number, in the prompt.
                var first = await TurnAsync(null);
                Assert.Contains(CodingLead.Role(ledger: true, 3).ReplaceLineEndings("\n"), first, StringComparison.Ordinal);
                Assert.Contains(CodingLead.TurnRule(3), first, StringComparison.Ordinal);
                Assert.DoesNotContain(Notice, first, StringComparison.Ordinal);

                await SetAsync(fixture, 1);
                var second = await TurnAsync("Second");
                Assert.Contains($"{Notice}\nThe user wants at most one subagent at work at a time. This replaces what was said before; " +
                    "subagents that are already at work go on.\n[/Harness subagents]\n\nSecond", second, StringComparison.Ordinal);
                Assert.Contains(CodingLead.TurnRule(1), second, StringComparison.Ordinal);

                await SetAsync(fixture, 0);
                var third = await TurnAsync("Third");
                Assert.Contains("do all the work yourself. You are not the lead now. Subagents that are already at work go on", third, StringComparison.Ordinal);
                Assert.DoesNotContain("You are the lead", third, StringComparison.Ordinal);

                // Said once.
                Assert.DoesNotContain(Notice, await TurnAsync("Fourth"), StringComparison.Ordinal);

                // The agent's own number again.
                await SetAsync(fixture, null);
                var fifth = await TurnAsync("Fifth");
                Assert.Contains("at most 3 subagents at work at the same time. This replaces", fifth, StringComparison.Ordinal);
                Assert.Contains("Your role as the lead applies again.", fifth, StringComparison.Ordinal);
                Assert.Contains(CodingLead.TurnRule(3), fifth, StringComparison.Ordinal);
                await SetAsync(fixture, SubagentNumber.Automatic);
                Assert.Contains("you decide how many are at work at the same time.", await TurnAsync("Sixth"), StringComparison.Ordinal);

                Assert.Equal(6, bodies.Count);
                AssertEachStartsWithTheOneBefore(bodies);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AWindowThatBeganWithoutALeadGetsTheRoleWithTheNumberAndTheNextWindowHasItInItsPrompt()
        {
            Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");
            var fixture = await CreateFixture();
            try
            {
                using var rig = await CodingRigAsync(fixture);
                await SetAsync(fixture, 0);
                async Task<string[]> TurnAsync(string? input)
                {
                    if (input is not null) await QueueRunAsync(fixture, input);
                    var request = (await RunCodingTurnAsync(fixture, rig, null, FunctionCall(0, "status", GitTools.InspectName, new { action = "status" })))[0];
                    return [.. request.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("content").ToString())];
                }
                var alone = await TurnAsync(null);
                Assert.Contains("The user wants no subagents here: do all the work yourself.\n", alone[0], StringComparison.Ordinal);
                Assert.DoesNotContain("Your role here is the lead", alone[0], StringComparison.Ordinal);

                await SetAsync(fixture, 4);
                var leads = await TurnAsync("Second");
                Assert.Equal(alone[0], leads[0]);
                Assert.Contains(CodingLead.Role(ledger: true, 4).ReplaceLineEndings("\n").TrimEnd() + "\n[/Harness subagents]\n\nSecond", leads[^1], StringComparison.Ordinal);

                // A compaction replaces the window: the next prompt carries the number itself.
                await ExecuteAsync(fixture.ConnectionString, $"""
                    INSERT INTO conversation_compactions(id,owner_user_id,conversation_id,trigger_run_id,status,cutoff_kind,cutoff_source_id,cutoff_created_at,
                        source_unit_count,source_rendered_tokens,source_digest,model,content,recent_content,output_rendered_tokens,created_at,completed_at,{PostgresTestSupport.CompactionProviderColumns})
                    SELECT gen_random_uuid(),owner_user_id,conversation_id,run_id,'succeeded','run',run_id,created_at,1,100,repeat('a',64),'summary',
                        'Earlier work.','',10,clock_timestamp(),clock_timestamp(),{PostgresTestSupport.CompactionProviderValues}
                    FROM messages WHERE conversation_id=@id AND run_id IS NOT NULL AND run_sequence=0 ORDER BY created_at LIMIT 1;
                    UPDATE execution_scopes SET active_compaction_id=(SELECT id FROM conversation_compactions WHERE conversation_id=@id) WHERE conversation_id=@id;
                    """, fixture.ConversationId);
                await SetAsync(fixture, 5);
                var next = await TurnAsync("Third");
                Assert.Contains(CodingLead.Role(ledger: true, 5).ReplaceLineEndings("\n"), next[0], StringComparison.Ordinal);
                Assert.EndsWith("Third", next[^1], StringComparison.Ordinal);
                Assert.DoesNotContain(Notice, next[^1], StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A native provider keeps its thread: it gets the notice in the next turn's input, and the prompt it hashes stays.
        [PostgreSqlFact]
        public async Task ANativeThreadGoesOnAndHearsTheNewNumber()
        {
            var (fixture, worker, adapter) = await NativeRunRigAsync();
            await using var ownedWorker = worker;
            try
            {
                async Task TurnAsync()
                {
                    var workspace = Workspace(fixture);
                    worker.ScriptCodexToolCalls((FileTools.ListName, new { path = "." }));
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                        providerTurnExecutor: adapter, providerNativeContinuation: adapter, execRuntime: new RecordingExecRuntime(workspace),
                        providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                }
                await TurnAsync();
                await SetAsync(fixture, 2);
                await QueueRunAsync(fixture, "Go on");
                await TurnAsync();
                var requests = worker.CodexRequests().Where(request => request.TryGetProperty("method", out _))
                    .Select(request => (Method: request.GetProperty("method").GetString(), Text: request.GetRawText())).ToArray();
                Assert.Single(requests, request => request.Method == "thread/start");
                Assert.Single(requests, request => request.Method == "thread/resume");
                var turns = requests.Where(request => request.Method == "turn/start").ToArray();
                Assert.Equal(2, turns.Length);
                Assert.DoesNotContain(Notice, turns[0].Text, StringComparison.Ordinal);
                Assert.Contains("The user wants at most 2 subagents at work at the same time. This replaces", turns[1].Text, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
