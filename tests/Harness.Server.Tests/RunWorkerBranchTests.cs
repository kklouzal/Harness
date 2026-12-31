using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A branch's first request starts with what the original sent up to the branch point, so the provider's cached prefix serves
// it (docs/context.md, "Branch"). Compared on the request bodies.
public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed record BranchPoint(Guid Id, string Kind, Guid Run, string Text);

    /// <summary>A conversation that runs against a scripted provider and records every request.</summary>
    private sealed class BranchRig(Fixture fixture, string providerType, Func<int, HttpResponseMessage> reply) : IDisposable
    {
        private readonly RuntimeStatusCapability _status = new();
        private HttpClient? _client;
        internal List<string> Bodies { get; } = [];
        internal WorkspaceSettings Workspace { get; } = RunWorkerPostgreSqlTests.Workspace(fixture);
        internal HttpClient Client => _client ??= new(new StubHandler(async request =>
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync());
            return reply(Bodies.Count);
        }));

        internal SkillStore? Skills { get; init; }

        internal static CancellationToken Token => TestContext.Current.CancellationToken;

        /// <summary>The runs' own configuration, which the context windows are keyed by, has the thinking control the endpoint needs.</summary>
        internal static Task ConfigureAsync(Fixture fixture) => ExecuteAsync(fixture.ConnectionString, """
            UPDATE providers SET configuration=@value::jsonb WHERE id=(SELECT provider_id FROM conversations WHERE id=@id);
            UPDATE runs SET provider_configuration=@value::jsonb WHERE conversation_id=@id AND status='queued';
            """, fixture.ConversationId, ThinkingTestConfiguration.Boolean);

        internal static async Task<Guid> QueueAsync(Fixture fixture, Guid conversation, string input)
        {
            var run = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user',@input);
                """, connection);
            command.Parameters.AddWithValue("run", run);
            command.Parameters.AddWithValue("owner", fixture.UserId);
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("input", input);
            await command.ExecuteNonQueryAsync(Token);
            return run;
        }

        /// <summary>Runs the queued turn and returns its first request's place in <see cref="Bodies"/>.</summary>
        internal async Task<int> RunAsync(IExecRuntime? runtime = null, ConversationWakeStore? wakes = null, Action<RunWorker.RunClaim>? claimed = null,
            ExecJobStore? jobs = null)
        {
            var first = Bodies.Count;
            var (executor, metrics, label) = TextualCallProvider(providerType, Client);
            var stored = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            var claim = stored with { ProviderType = providerType };
            claimed?.Invoke(stored);
            try
            {
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace, Client, claim, providerTurnExecutor: executor,
                    providerPromptMetrics: metrics, providerDisplayName: label, execRuntime: runtime ?? new RecordingExecRuntime(Workspace),
                    conversationWakeStore: wakes, execJobStore: jobs, runtimeContextStatusService: new RuntimeContextStatusService(),
                    providerRuntimeSystemMessage: _status, timeProvider: new RetryDelayTimeProvider(), skillStore: Skills);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A step limit or a third cut reply ends the run, as RunWorker records it.
                await ExecuteAsync(fixture.ConnectionString,
                    "UPDATE runs SET status='failed',completed_at=clock_timestamp(),error=left(@value,1000) WHERE id=@id", stored.Id, exception.Message);
            }
            return first;
        }

        internal async Task<Guid> BranchAsync(Guid conversation, Guid message)
        {
            var outcome = await new ConversationBranchService(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"))
                .BranchAsync(fixture.UserId, conversation, message, null, Token);
            Assert.True(outcome.Status == ConversationBranchStatus.Created, $"{outcome.Status}: {outcome.Message}");
            return outcome.ConversationId!.Value;
        }

        /// <summary>Every message of the conversation that a person or the agent wrote, in order; of the agent's, the last of each turn.</summary>
        internal async Task<List<BranchPoint>> PointsAsync(Guid conversation)
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand("""
                SELECT m.id, m.role, r.id, CASE WHEN m.role='user' THEN left(m.content, COALESCE((SELECT min(start_offset) FROM conversation_input_appends p WHERE p.message_id=m.id), 100000)) ELSE m.content END,
                       r.created_at, m.run_sequence::numeric
                FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.conversation_id=@conversation
                  AND (m.role='user' OR m.run_sequence=(SELECT max(run_sequence) FROM messages WHERE run_id=r.id))
                UNION ALL
                SELECT p.id, 'steering', r.id, substring(m.content FROM p.start_offset+1 FOR p.end_offset-p.start_offset), r.created_at,
                       p.after_sequence + 0.5 + p.start_offset/10000000.0
                FROM conversation_input_appends p JOIN messages m ON m.id=p.message_id JOIN runs r ON r.id=m.run_id
                WHERE p.conversation_id=@conversation AND p.origin='user_steering'
                ORDER BY 5, 6;
                """, connection);
            command.Parameters.AddWithValue("conversation", conversation);
            var points = new List<BranchPoint>();
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token)) points.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3)));
            return points;
        }

        /// <summary>The request's messages before the one that contains the text (and its status), and everything else in it.</summary>
        internal static (string[] Before, string Message, string Other)? Split(string body, string text)
        {
            using var json = JsonDocument.Parse(body);
            var messages = RequestMessages(json.RootElement);
            static string Content(JsonElement message) => message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                ? content.GetString()! : "";
            var at = Array.FindIndex(messages, message => Content(message).Contains(text, StringComparison.Ordinal));
            if (at < 0) return null;
            var message = Content(messages[at]);
            if (at > 0 && Content(messages[at - 1]).Contains(StatusMarker, StringComparison.Ordinal)) at--;
            return ([.. messages[..at].Select(sent => sent.GetRawText())], message,
                string.Join('\n', json.RootElement.EnumerateObject().Where(property => property.Name is not ("messages" or "max_tokens" or "max_completion_tokens"))
                    .Select(property => $"{property.Name}: {property.Value.GetRawText()}")));
        }

        /// <summary>Branches at the point, sends a turn there and compares its request with the original's that first had the
        /// message <paramref name="next"/>, the one that followed the point.</summary>
        internal async Task<Guid> AssertBranchSendsWhatWasSentAsync(Guid conversation, BranchPoint point, string next, int sent)
        {
            var original = Bodies.Take(sent).Select(body => Split(body, next)).First(split => split is not null)!.Value;
            var branch = await BranchAsync(conversation, point.Id);
            const string text = "Something else instead.";
            await QueueAsync(fixture, branch, text);
            var branched = Split(Bodies[await RunAsync()], text)!.Value;
            // Follow-ups that arrived together are one message: a branch at a later one of them keeps those before it.
            var together = point.Kind == "steering" && branched.Before.Length == original.Before.Length + 1;
            Assert.True(original.Before.SequenceEqual(together ? branched.Before[..^1] : branched.Before),
                $"{point}\n--- sent\n{string.Join('\n', original.Before.Select(sent => preview(sent)))}\n--- branch\n{string.Join('\n', branched.Before.Select(sent => preview(sent)))}");
            if (together) Assert.StartsWith(JsonDocument.Parse(branched.Before[^1]).RootElement.GetProperty("content").GetString()!, original.Message, StringComparison.Ordinal);
            static string preview(string sent) => sent[..Math.Min(sent.Length, 160)];
            Assert.Equal(original.Other, branched.Other);
            return branch;
        }

        public void Dispose() => _client?.Dispose();
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerBranchCases
    {
        // Steering, wakes, several tools at once, cut replies, step limits and failures, in any order: a branch at every message
        // of the conversation sends what the original had sent up to there.
        [PostgreSqlTheory]
        [InlineData(1, ProviderTypes.LlamaCpp)]
        [InlineData(2, ProviderTypes.TensorFold)]
        [InlineData(3, ProviderTypes.Vllm)]
        public async Task ABranchAtAnyMessageStartsWithTheBytesTheOriginalSent(int seed, string providerType)
        {
            var token = TestContext.Current.CancellationToken;
            var random = new Random(seed);
            var fixture = await CreateFixture();
            try
            {
                await BranchRig.ConfigureAsync(fixture);
                var texts = 0;
                string Text() => $"<text {++texts}>" + string.Concat(Enumerable.Range(0, random.Next(0, 5))
                    .Select(_ => new[] { "🙂", "é", "\n\n", "漢字", " ", "[User steering follow-up]\n" }[random.Next(6)])) + "end";
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var notifications = new UserNotificationBroadcaster();
                using var cancellation = new RunCancellationCoordinator();
                using var wakeSignal = new ConversationWakeSignal();
                var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), wakeSignal);
                var (steps, calls, arrived) = (0, 0, 0);
                using var rig = new BranchRig(fixture, providerType, _ =>
                {
                    if (--steps <= 0) return Sse(HttpStatusCode.OK, TextStream("Done " + Text(), reasoningContent: "Thought " + Text()));
                    return random.Next(4) switch
                    {
                        0 => Sse(HttpStatusCode.OK, LengthStream("Cut " + Text())),
                        1 => Sse(HttpStatusCode.OK, ToolStream($"call-{++calls}", ExecTool.Name, "{\"command\":\"printf one\"}", assistantContent: Text(),
                            reasoningContent: "Thought " + Text())),
                        _ => Sse(HttpStatusCode.OK, ToolCallsStream(Enumerable.Range(0, random.Next(1, 4)).Select(index => new
                        {
                            index,
                            id = $"call-{++calls}",
                            type = "function",
                            function = new { name = ExecTool.Name, arguments = "{\"command\":\"printf many\"}" }
                        })))
                    };
                });
                var steering = SteeringService(fixture, rig.Client, broadcaster, notifications, cancellation);
                RunWorker.RunClaim? stored = null;
                var runtime = new RecordingExecRuntime(rig.Workspace)
                {
                    ExecutionOverride = async execution =>
                    {
                        for (var count = random.Next(0, 3); count > 0; count--)
                            if (random.Next(3) == 0)
                                await ExecuteAsync(fixture.ConnectionString, """
                                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                                    SELECT gen_random_uuid(),owner_user_id,conversation_id,'runtime',gen_random_uuid(),@value,clock_timestamp()-interval '1 second'
                                    FROM runs WHERE id=@id;
                                    """, stored!.Id, Text());
                            else await steering.ApplyAsync(fixture.UserId, stored!.Id, $"request-{++arrived}", Text(), token);
                        return await ExecTool.ExecuteAsync("printf x", rig.Workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                            TimeSpan.FromSeconds(10), execution, Guid.NewGuid());
                    }
                };
                for (var run = 0; run < 5; run++)
                {
                    // A follow-up that a run could not take any more has started the next one.
                    if (run > 0 && !await SchemaVersionFivePostgreSqlTests.ScalarAsync<bool>(fixture.ConnectionString,
                            "SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=@id AND status='queued')", ("id", fixture.ConversationId)))
                        await BranchRig.QueueAsync(fixture, fixture.ConversationId, Text());
                    if (random.Next(3) == 0) await ExecuteAsync(fixture.ConnectionString,
                        "UPDATE runs SET step_limit=@value WHERE conversation_id=@id AND status='queued'", fixture.ConversationId, random.Next(2, 5));
                    steps = random.Next(2, 6);
                    await rig.RunAsync(runtime, wakes, claim => stored = claim);
                }
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE conversation_id=@id AND status='queued'",
                    fixture.ConversationId);
                await BranchRig.QueueAsync(fixture, fixture.ConversationId, "<last>");
                await rig.RunAsync();

                var sent = rig.Bodies.Count;
                var points = await rig.PointsAsync(fixture.ConversationId);
                var compared = 0;
                for (var index = 0; index < points.Count; index++)
                {
                    var point = points[index];
                    // A reply ends its turn; the message that followed it opened the next one. Any other point is that message itself.
                    var next = point.Kind == "assistant" ? points.Skip(index).FirstOrDefault(later => later.Run != point.Run)?.Text : point.Text;
                    if (next is null || rig.Bodies.Take(sent).All(body => BranchRig.Split(body, next) is null)) continue;
                    // What joined the turn's message before its first request is a part of that message.
                    compared++;
                    await rig.AssertBranchSendsWhatWasSentAsync(fixture.ConversationId, point, next, sent);
                }
                Assert.InRange(compared, 10, int.MaxValue);
                Assert.Contains(points, point => point.Kind == "steering");
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The summary that applied at the point goes along, never a later one, and the branch's first turn, only that one, hears
        // that the commands and subagents of its history are not here.
        [PostgreSqlFact]
        public async Task ABranchHasTheSummaryThatAppliedAtItsPoint()
        {
            var fixture = await CreateFixture();
            try
            {
                await BranchRig.ConfigureAsync(fixture);
                using var rig = new BranchRig(fixture, ProviderTypes.LlamaCpp, call => Sse(HttpStatusCode.OK, TextStream($"<reply {call}>")));
                List<Guid> runs = [fixture.RunId];
                await rig.RunAsync();
                foreach (var turn in Enumerable.Range(2, 5))
                {
                    if (turn is 4 or 6) await SummarizeAsync(runs[turn - 3], $"Summary before turn {turn}.");
                    runs.Add(await BranchRig.QueueAsync(fixture, fixture.ConversationId, $"<turn {turn}>"));
                    await rig.RunAsync();
                }
                var sent = rig.Bodies.Count;
                Assert.Contains("Summary before turn 4.", rig.Bodies[3], StringComparison.Ordinal);
                Assert.Contains("Summary before turn 6.", rig.Bodies[5], StringComparison.Ordinal);

                var points = await rig.PointsAsync(fixture.ConversationId);
                foreach (var point in points.Where(point => point.Run != runs[0] || point.Kind == "assistant"))
                {
                    var turn = runs.IndexOf(point.Run) + 1;
                    // The turns after the replies to 3 and 5 were sent with a summary made after them.
                    if (point.Kind == "assistant" && turn is 3 or 5 or 6) continue;
                    var branch = await rig.AssertBranchSendsWhatWasSentAsync(fixture.ConversationId, point, point.Kind == "assistant" ? $"<turn {turn + 1}>" : point.Text, sent);
                    var first = rig.Bodies[^1];
                    // A person's message goes back to before its turn, which was sent with the summary made for it.
                    Assert.Equal(turn >= 4, first.Contains("Summary before turn", StringComparison.Ordinal));
                    Assert.Equal(1, Occurrences(first, ConversationBranchNote.Text));
                    await BranchRig.QueueAsync(fixture, branch, "And on.");
                    var second = rig.Bodies[await rig.RunAsync()];
                    // Once, where it was said.
                    Assert.Equal(1, Occurrences(second, ConversationBranchNote.Text));
                    AssertEachStartsWithTheOneBefore([first, second]);
                }
                Assert.Equal(1L, await SchemaVersionFivePostgreSqlTests.ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(DISTINCT active_compaction_id) FROM execution_scopes WHERE conversation_id=@id", ("id", fixture.ConversationId)));

                async Task SummarizeAsync(Guid through, string content) => await ExecuteAsync(fixture.ConnectionString, $"""
                    INSERT INTO conversation_compactions(id,owner_user_id,conversation_id,parent_compaction_id,status,cutoff_kind,cutoff_source_id,cutoff_created_at,
                        source_unit_count,source_rendered_tokens,source_digest,model,content,recent_content,output_rendered_tokens,created_at,completed_at,{PostgresTestSupport.CompactionProviderColumns})
                    SELECT gen_random_uuid(),m.owner_user_id,m.conversation_id,scope.active_compaction_id,'succeeded','run',m.run_id,m.created_at,1,100,repeat('a',64),'summary',
                        @value,'',10,clock_timestamp(),clock_timestamp(),{PostgresTestSupport.CompactionProviderValues}
                    FROM messages m JOIN execution_scopes scope ON scope.id=m.execution_scope_id WHERE m.run_id=@id AND m.run_sequence=0;
                    UPDATE execution_scopes scope SET active_compaction_id=(SELECT id FROM conversation_compactions c WHERE c.conversation_id=scope.conversation_id
                        ORDER BY completed_at DESC LIMIT 1) WHERE conversation_id=(SELECT conversation_id FROM runs WHERE id=@id);
                    """, through, content);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }

            static int Occurrences(string text, string part) => text.Split(part).Length - 1;
        }

        // A skill stays where it was given and is not given again, and a file is named as it was, though the branch has rows of its own.
        [PostgreSqlFact]
        public async Task ABranchHasTheSkillsAndFilesOfItsTurns()
        {
            var fixture = await CreateFixture();
            try
            {
                await BranchRig.ConfigureAsync(fixture);
                var skills = new SkillStore(fixture.ConnectionString);
                await skills.SetModeAsync(fixture.UserId, SkillMode.Active, BranchRig.Token);
                await skills.CreateUserSkillAsync(fixture.UserId, SkillContractTests.Example, BranchRig.Token);
                await ExecuteAsync(fixture.ConnectionString, """
                    UPDATE messages SET content='Validate a zebra archive.' WHERE run_id=@id AND run_sequence=0;
                    INSERT INTO message_attachments(id,owner_user_id,agent_id,conversation_id,message_id,ordinal,original_file_name,kind,media_type,byte_length,
                        sha256,content,workspace_relative_path,attached_at)
                    SELECT gen_random_uuid(),m.owner_user_id,c.agent_id,c.id,m.id,0,'zebra.txt','file','text/plain',5,sha256('zebra'),'zebra',
                        'inbox/' || gen_random_uuid() || '/zebra.txt',clock_timestamp()
                    FROM messages m JOIN conversations c ON c.id=m.conversation_id WHERE m.run_id=@id AND m.run_sequence=0;
                    """, fixture.RunId);
                using var rig = new BranchRig(fixture, ProviderTypes.LlamaCpp, call => Sse(HttpStatusCode.OK, TextStream($"<reply {call}>"))) { Skills = skills };
                await rig.RunAsync();
                var point = (await rig.PointsAsync(fixture.ConversationId))[^1];
                await BranchRig.QueueAsync(fixture, fixture.ConversationId, "<turn 2>");
                await rig.RunAsync();
                await rig.AssertBranchSendsWhatWasSentAsync(fixture.ConversationId, point, "<turn 2>", 2);
                Assert.All([rig.Bodies[0], rig.Bodies[^1]], body =>
                {
                    Assert.Equal(2, body.Split("Check zebra archive members safely.").Length);
                    Assert.Equal(2, body.Split("/zebra.txt").Length);
                });
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A later turn with another reasoning level takes the earlier turns' notes over (RuntimeStatusFrames.ContinueAsync): a
        // branch before it has them all the same, with that level and with the earlier one.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABranchBeforeALaterReasoningLevelHasTheNotesOfItsTurns(bool back)
        {
            var fixture = await CreateFixture();
            try
            {
                await BranchRig.ConfigureAsync(fixture);
                using var rig = new BranchRig(fixture, ProviderTypes.LlamaCpp, call => Sse(HttpStatusCode.OK, TextStream($"<reply {call}>")));
                await rig.RunAsync();
                var point = (await rig.PointsAsync(fixture.ConversationId))[^1];
                await ExecuteAsync(fixture.ConnectionString, "UPDATE conversations SET reasoning_effort='on' WHERE id=@id", fixture.ConversationId);
                await BranchRig.QueueAsync(fixture, fixture.ConversationId, "<turn 2>");
                await rig.RunAsync();
                var branch = await rig.BranchAsync(fixture.ConversationId, point.Id);
                if (back) await ExecuteAsync(fixture.ConnectionString, "UPDATE conversations SET reasoning_effort=NULL WHERE id=@id", branch);
                await BranchRig.QueueAsync(fixture, branch, "<turn 2>");
                await rig.RunAsync();
                Assert.Equal("", await SchemaVersionFivePostgreSqlTests.ScalarAsync<string>(fixture.ConnectionString,
                    "SELECT COALESCE(string_agg(error, '; '), '') FROM runs WHERE owner_user_id=@id", ("id", fixture.UserId)));
                var (sent, branched) = (BranchRig.Split(rig.Bodies[1], "<turn 2>")!.Value, BranchRig.Split(rig.Bodies[2], "<turn 2>")!.Value);
                Assert.Contains(sent.Before, message => message.Contains(StatusMarker, StringComparison.Ordinal));
                Assert.Equal(sent.Before, branched.Before);
                if (!back) Assert.Equal(sent.Other, branched.Other);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Codex: the branch's first turn forks the original's thread after the last turn they share, and goes on in its own. A
        // thread that is gone is replaced by one with the whole history.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABranchForksTheNativeThreadOfItsOriginal(bool gone)
        {
            const string missing = "019b0000-0000-7000-8000-000000000000";
            var (fixture, worker, adapter) = await NativeRunRigAsync();
            await using var ownedWorker = worker;
            try
            {
                await TurnAsync();
                await BranchRig.QueueAsync(fixture, fixture.ConversationId, "Second turn");
                await TurnAsync();
                if (gone) await ExecuteAsync(fixture.ConnectionString, """
                    UPDATE execution_scopes SET provider_continuation_id=@value WHERE conversation_id=@id;
                    UPDATE runs SET provider_continuation_id=@value WHERE conversation_id=@id;
                    """, fixture.ConversationId, missing);
                var thread = gone ? missing : "fixture-thread";
                var reply = await SchemaVersionFivePostgreSqlTests.ScalarAsync<Guid>(fixture.ConnectionString,
                    "SELECT id FROM messages WHERE run_id=@id AND role='assistant' ORDER BY run_sequence DESC LIMIT 1", ("id", fixture.RunId));
                using var rig = new BranchRig(fixture, ProviderTypes.Codex, _ => throw new InvalidOperationException());
                var branch = await rig.BranchAsync(fixture.ConversationId, reply);
                Assert.Equal($"{thread} fixture-turn", await ThreadAsync(branch));
                var before = worker.CodexRequests().Count();
                await BranchRig.QueueAsync(fixture, branch, "Something else");
                await TurnAsync();
                await BranchRig.QueueAsync(fixture, branch, "And on");
                await TurnAsync();

                var requests = worker.CodexRequests().Skip(before).Where(request => request.TryGetProperty("method", out var method)
                    && method.GetString() is "thread/start" or "thread/resume" or "thread/fork" or "thread/inject_items" or "turn/start").ToArray();
                string[] expected = gone
                    ? ["thread/fork", "thread/start", "thread/inject_items", "turn/start", "thread/resume", "turn/start"]
                    : ["thread/fork", "turn/start", "thread/resume", "turn/start"];
                Assert.Equal(expected, requests.Select(request => request.GetProperty("method").GetString()));
                var fork = requests[0].GetProperty("params");
                Assert.Equal(thread, fork.GetProperty("threadId").GetString());
                Assert.Equal("fixture-turn", fork.GetProperty("lastTurnId").GetString());
                var own = gone ? "fixture-thread" : "forked-thread";
                Assert.All(requests.Where(request => request.GetProperty("method").GetString() is "turn/start" or "thread/resume"),
                    request => Assert.Equal(own, request.GetProperty("params").GetProperty("threadId").GetString()));
                var turns = requests.Where(request => request.GetProperty("method").GetString() == "turn/start").Select(request => request.GetRawText()).ToArray();
                Assert.Contains(ConversationBranchNote.Text, turns[0], StringComparison.Ordinal);
                Assert.Contains("Something else", turns[0], StringComparison.Ordinal);
                Assert.DoesNotContain(ConversationBranchNote.Text, turns[1], StringComparison.Ordinal);
                // Each has a thread of its own now, and the copied turn is named as one of the forked thread.
                Assert.Equal($"{own} ", await ThreadAsync(branch));
                Assert.Equal($"{thread} ", await ThreadAsync(fixture.ConversationId));
                Assert.Equal(gone ? 1L : 0L, await SchemaVersionFivePostgreSqlTests.ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM runs WHERE conversation_id=@id AND provider_continuation_id=@thread", ("id", branch), ("thread", thread)));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }

            Task<string> ThreadAsync(Guid conversation) => SchemaVersionFivePostgreSqlTests.ScalarAsync<string>(fixture.ConnectionString,
                "SELECT provider_continuation_id || ' ' || COALESCE(provider_continuation_fork_turn_id, '') FROM execution_scopes WHERE conversation_id=@id", ("id", conversation));

            async Task TurnAsync()
            {
                var workspace = Workspace(fixture);
                worker.ScriptCodexToolCalls((FileTools.ListName, new { path = "." }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: adapter, providerNativeContinuation: adapter, execRuntime: new RecordingExecRuntime(workspace),
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
            }
        }

        // The history names a command and a subagent of the other chat: asked for them, the branch says whose they are.
        [PostgreSqlFact]
        public async Task ABranchSaysThatACommandOrSubagentOfItsHistoryIsNotHere()
        {
            var fixture = await CreateFixture();
            try
            {
                await BranchRig.ConfigureAsync(fixture);
                var job = Guid.NewGuid();
                using var rig = new BranchRig(fixture, ProviderTypes.LlamaCpp, call => Sse(HttpStatusCode.OK, call == 2
                    ? ToolCallsStream([
                        new { index = 0, id = "call-job", type = "function", function = new { name = ExecStatusTool.Name, arguments = $$"""{"job_id":"{{job}}"}""" } },
                        new { index = 1, id = "call-stop", type = "function", function = new { name = ExecCancelTool.Name, arguments = $$"""{"job_id":"{{job}}"}""" } }])
                    : TextStream($"<reply {call}>")));
                await rig.RunAsync();
                var branch = await rig.BranchAsync(fixture.ConversationId, (await rig.PointsAsync(fixture.ConversationId))[^1].Id);
                await BranchRig.QueueAsync(fixture, branch, "How is the build?");
                using var wake = new ExecJobWakeSignal();
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var cancellations = new ExecJobCancellationCoordinator();
                var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
                await rig.RunAsync(jobs: new ExecJobStore(configuration, rig.Workspace.AgentRoots(), wake, broadcaster, cancellations));
                Assert.Equal(2, rig.Bodies[^1].Split(ConversationBranchNote.Unknown).Length - 1);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
