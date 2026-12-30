using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Subagents' reports reach the main agent whole, whatever their size and however many (docs/execution.md, Reports).
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerLongReportCases(ITestOutputHelper output)
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        // Text whose every line differs, with characters of two, three and four bytes, that nothing could shorten unnoticed.
        private static string Text(string name, int length)
        {
            var text = new System.Text.StringBuilder(length + 80);
            for (var line = 1; text.Length < length; line++) text.Append(name).Append(' ').Append(line).Append(": héllo, 漢字 \"quoted\" 🙂 done.\n");
            text.Length = length - 1;
            return text.Append('.').ToString();
        }

        private static ConversationWakeStore Wakes(Fixture fixture, ConversationWakeSignal signal) =>
            new(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), signal);

        // The conversation's finished first run made these members, and each has now reported.
        private static async Task ReportAsync(Fixture fixture, params string[] reports)
        {
            var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
            using var cancellation = new RunCancellationCoordinator();
            using var signal = new ConversationWakeSignal();
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var jobWake = new ExecJobWakeSignal();
            using var jobCancellation = new ExecJobCancellationCoordinator();
            var store = new SubagentStore(configuration, cancellation, signal, broadcaster,
                new ExecJobStore(configuration, new WorkspaceSettings(Path.GetTempPath()).AgentRoots(), jobWake, broadcaster, jobCancellation));
            var provider = await SchemaVersionFivePostgreSqlTests.ScalarAsync<Guid>(fixture.ConnectionString, "SELECT provider_id FROM runs WHERE id=@id", ("id", fixture.RunId));
            var parent = new RunWorker.RunClaim(fixture.RunId, fixture.UserId, fixture.ConversationId, provider, "Provider", ProviderTypes.TensorFold,
                null, "test-model", null, TimeSpan.FromSeconds(60), AgentId: fixture.AgentId);
            await ExecuteAsync(fixture.ConnectionString, "UPDATE runs SET status='running',completed_at=NULL WHERE id=@id", fixture.RunId);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(Token);
            for (var index = 0; index < reports.Length; index++)
            {
                var tool = Guid.NewGuid();
                await using (var insert = new NpgsqlCommand("""
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,command,status,requested_at,started_at)
                    SELECT @tool,@owner,@agent,@conversation,@run,next,next,@call,'subagent','running',clock_timestamp(),clock_timestamp()
                    FROM (SELECT 100+count(*)::integer AS next FROM tool_executions WHERE run_id=@run) numbered;
                    """, connection))
                {
                    insert.Parameters.AddWithValue("tool", tool);
                    insert.Parameters.AddWithValue("owner", fixture.UserId);
                    insert.Parameters.AddWithValue("agent", fixture.AgentId);
                    insert.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    insert.Parameters.AddWithValue("run", fixture.RunId);
                    insert.Parameters.AddWithValue("call", tool.ToString());
                    await insert.ExecuteNonQueryAsync(Token);
                }
                var child = await SubagentTestSupport.CreateAndStartAsync(store, configuration, fixture.ConnectionString, parent, tool,
                    $"Part {index}", $"Inspect part {index}.", Token);
                await using (var finish = new NpgsqlCommand("""
                    UPDATE runs SET status='succeeded',started_at=clock_timestamp(),completed_at=clock_timestamp() WHERE id=@child;
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                        SELECT gen_random_uuid(),owner_user_id,conversation_id,id,1,'assistant',@report FROM runs WHERE id=@child;
                    """, connection))
                {
                    finish.Parameters.AddWithValue("child", child.RunId);
                    finish.Parameters.AddWithValue("report", reports[index]);
                    await finish.ExecuteNonQueryAsync(Token);
                }
                await store.SettleAsync(fixture.UserId, child.RunId, Token);
                await store.ReconcileAsync(Token);
            }
            // The rows of the creations are no part of what these tests send.
            await ExecuteAsync(fixture.ConnectionString, """
                UPDATE team_members SET creation_tool_id=NULL WHERE parent_conversation_id=(SELECT conversation_id FROM runs WHERE id=@id);
                DELETE FROM tool_executions WHERE run_id=@id;
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@id;
                """, fixture.RunId);
        }

        private static async Task<bool> QueueAsync(Fixture fixture, ConversationWakeStore wakes) =>
            await wakes.TryQueueDueRunAsync(fixture.UserId, fixture.ConversationId, ProviderTypes.TensorFold, null, DateTime.UtcNow.AddSeconds(1), Token) is not null;

        // What of the reports has not reached the main agent yet, in characters.
        private static Task<long> WaitingAsync(Fixture fixture) => SchemaVersionFivePostgreSqlTests.ScalarAsync<long>(fixture.ConnectionString, """
            SELECT COALESCE(sum(char_length(content)-COALESCE(part_ends[cardinality(part_ends)],0)),0)::bigint FROM conversation_wakes
            WHERE conversation_id=@id AND delivered_at IS NULL
            """, ("id", fixture.ConversationId));

        private static bool IsTurn(string chat)
        {
            using var body = JsonDocument.Parse(chat);
            return body.RootElement.TryGetProperty("tools", out _);
        }

        private static string[] Inputs(string chat)
        {
            using var body = JsonDocument.Parse(chat);
            return [.. RequestMessages(body.RootElement).Where(message => message.GetProperty("role").GetString() == "user")
                .Select(message => message.GetProperty("content").GetString()!)];
        }

        private static string[] Chats(CountingServer server) =>
            [.. server.Take().Where(call => call.Kind == CountingServer.Chat).Select(call => call.Body!)];

        // The first run, whose prompt says how large the fixed part is, and a window with this much room beside it.
        private static async Task<CountingRun> StartAsync(Fixture fixture, CountingServer server, ConversationWakeStore wakes, int? room)
        {
            var run = await CountingRun.CreateAsync(fixture, server);
            await ExecuteAsync(fixture.ConnectionString, """
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
                    SELECT @id, NULL, 'Summaries '||@id, type, base_url, model, request_timeout_seconds, TRUE, 90, configuration FROM providers WHERE id=@value;
                INSERT INTO provider_defaults (owner_user_id) VALUES (NULL) ON CONFLICT DO NOTHING;
                UPDATE provider_defaults SET default_compaction_provider_id=@id WHERE owner_user_id IS NULL;
                """, Guid.NewGuid(), await ScalarAsync<Guid>(fixture.ConnectionString, "SELECT provider_id FROM runs WHERE id=@id", fixture.RunId));
            await run.ExecuteAsync();
            run.Wakes = wakes;
            var fixedPart = CountingServer.Tokens(Assert.Single(Chats(server)));
            // Beside the fixed part and the room: the turn's free 8,192 tokens and the reply's 64.
            if (room is { } tokens) server.Window = fixedPart + tokens + 8_192 + 64;
            return run;
        }

        [PostgreSqlFact]
        public async Task ReportsOfAnySizeArriveWholeInOneTurnAndEveryRequestExtendsTheOneBefore()
        {
            var fixture = await CreateFixture();
            using var signal = new ConversationWakeSignal();
            try
            {
                var server = new CountingServer(_ => TextStream("Done."));
                var wakes = Wakes(fixture, signal);
                var run = await StartAsync(fixture, server, wakes, null);
                string[] reports = [Text("short", 900), Text("old limit", 8_001), Text("long", 200_000)];
                await ReportAsync(fixture, reports);
                Assert.True(await QueueAsync(fixture, wakes));
                await run.ExecuteAsync();
                var request = Assert.Single(Chats(server));
                var input = Inputs(request)[^1];
                Assert.All(reports, report => Assert.Contains("\nStatus: finished\n\n" + report, input, StringComparison.Ordinal));
                Assert.Equal(0, await WaitingAsync(fixture));
                Assert.False(await QueueAsync(fixture, wakes));

                // The next run sends the same bytes again, and then its own.
                await run.QueueAsync("And then?");
                await run.ExecuteAsync();
                AssertEachStartsWithTheOneBefore([request, Assert.Single(Chats(server))]);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Together they are more than one message may hold, so the last one follows in a turn of its own.
        [PostgreSqlFact]
        public async Task ReportsNearAMebibyteArriveWhole()
        {
            var fixture = await CreateFixture();
            using var signal = new ConversationWakeSignal();
            try
            {
                var server = new CountingServer(_ => TextStream("Done.")) { Window = 4_000_000 };
                var wakes = Wakes(fixture, signal);
                var run = await StartAsync(fixture, server, wakes, null);
                string[] reports = [new('a', 1_030_000), Text("second", 400_000)];
                await ReportAsync(fixture, reports);
                for (var turn = 0; turn < 2; turn++)
                {
                    Assert.True(await QueueAsync(fixture, wakes));
                    await run.ExecuteAsync();
                    Assert.Contains(reports[turn], Inputs(Chats(server)[^1])[^1], StringComparison.Ordinal);
                }
                Assert.Equal(0, await WaitingAsync(fixture));
                Assert.False(await QueueAsync(fixture, wakes));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task SixteenLargeReportsNearTheContextLimitArriveWholeOneTurnAfterAnother()
        {
            var fixture = await CreateFixture();
            using var signal = new ConversationWakeSignal();
            try
            {
                var server = new CountingServer(_ => TextStream("Noted."));
                var wakes = Wakes(fixture, signal);
                var run = await StartAsync(fixture, server, wakes, 36_000);
                var reports = Enumerable.Range(0, 16).Select(index => Text($"report {index}", 60_000)).ToArray();
                await ReportAsync(fixture, reports);
                var waiting = await WaitingAsync(fixture);
                var (turns, chats) = (0, new List<string>());
                while (await QueueAsync(fixture, wakes))
                {
                    turns++;
                    await run.ExecuteAsync();
                    chats.AddRange(Chats(server));
                    var left = await WaitingAsync(fixture);
                    Assert.True(left < waiting, $"Turn {turns} delivered nothing.");
                    waiting = left;
                }
                output.WriteLine($"{turns} turns, {chats.Count - turns} summaries, window {server.Window}.");
                Assert.Equal(0, waiting);
                Assert.InRange(turns, 8, reports.Length);
                Assert.Equal(turns, chats.Count(IsTurn));
                var inputs = chats.Where(IsTurn).Select(chat => Inputs(chat)[^1]).ToArray();
                Assert.All(reports, report => Assert.Single(inputs, input => input.Contains(report, StringComparison.Ordinal)));
                Assert.All(chats.Where(IsTurn), chat => Assert.True(CountingServer.Tokens(chat) + 64 <= server.Window));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AReportLargerThanTheContextArrivesInPartsThatAreItsExactText()
        {
            var fixture = await CreateFixture();
            using var signal = new ConversationWakeSignal();
            try
            {
                var server = new CountingServer(_ => TextStream("Noted."));
                var wakes = Wakes(fixture, signal);
                var run = await StartAsync(fixture, server, wakes, 24_000);
                await ReportAsync(fixture, Text("huge", 200_000));
                var report = await SchemaVersionFivePostgreSqlTests.ScalarAsync<string>(fixture.ConnectionString,
                    "SELECT content FROM conversation_wakes WHERE conversation_id=@id", ("id", fixture.ConversationId));
                var (turns, chats, received) = (0, new List<string>(), "");
                while (await QueueAsync(fixture, wakes))
                {
                    turns++;
                    await run.ExecuteAsync();
                    chats.AddRange(Chats(server));
                    var input = Inputs(chats[^1])[^1];
                    Assert.Contains($"[Harness event part {turns} of ", input, StringComparison.Ordinal);
                    var ends = await SchemaVersionFivePostgreSqlTests.ScalarAsync<int[]>(fixture.ConnectionString,
                        "SELECT part_ends FROM conversation_wakes WHERE conversation_id=@id", ("id", fixture.ConversationId));
                    var part = report[received.Length..(ends.Length == turns ? ends[^1] : report.Length)];
                    Assert.NotEmpty(part);
                    Assert.Contains("\n\n" + part, input, StringComparison.Ordinal);
                    received += part;
                }
                output.WriteLine($"{turns} turns, {chats.Count - turns} summaries, window {server.Window}.");
                Assert.Equal(report, received);
                Assert.InRange(turns, 4, 12);
                Assert.Contains($"[Harness event part {turns} of {turns}]", Inputs(chats[^1])[^1], StringComparison.Ordinal);
                Assert.Equal(0, await WaitingAsync(fixture));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The provider is down when the reports are to be counted: the turn has sent nothing yet, so it takes them when it resumes.
        [PostgreSqlFact]
        public async Task ARunThatPausedBeforeItsFirstRequestTakesItsReportsWhenItResumes()
        {
            var fixture = await CreateFixture();
            await using var harness = new PauseHarness(fixture.ConnectionString);
            using var signal = new ConversationWakeSignal();
            try
            {
                var server = new CountingServer(_ => TextStream("Done."));
                var wakes = Wakes(fixture, signal);
                var run = await StartAsync(fixture, server, wakes, null);
                run.Pauses = harness.Pauses;
                var report = Text("long", 50_000);
                await ReportAsync(fixture, report);
                Assert.True(await QueueAsync(fixture, wakes));
                server.FailCounts = true;
                await Assert.ThrowsAsync<RunPausedException>(() => run.ExecuteAsync());
                Assert.Empty(Chats(server));
                server.FailCounts = false;
                await harness.Pauses.ProviderRecoveredAsync(run.Claim!.ProviderId, Live(run.Claim), Token);
                harness.Pauses.Claimed(run.Claim.Id);
                await run.ExecuteAsync();
                Assert.Contains(report, Inputs(Assert.Single(Chats(server)))[^1], StringComparison.Ordinal);
                Assert.Equal(0, await WaitingAsync(fixture));
                Assert.False(await QueueAsync(fixture, wakes));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Reports that become ready while a turn works join it whole between two calls when they fit; one that does not waits, and
        // is not counted again at each step.
        [PostgreSqlFact]
        public async Task AReportJoinsARunningTurnWhenItFitsAndOtherwiseWaitsForTheNext()
        {
            var fixture = await CreateFixture();
            using var signal = new ConversationWakeSignal();
            try
            {
                var step = 0;
                var server = new CountingServer(_ => step is > 0 and < 4 ? ToolStream($"call-{step}", ExecTool.Name, "{\"command\":\"printf x\"}") : TextStream("Done."));
                var wakes = Wakes(fixture, signal);
                var run = await StartAsync(fixture, server, wakes, 36_000);
                string[] reports = [Text("fits", 30_000), Text("waits", 60_000)];
                await ReportAsync(fixture, reports);
                await run.QueueAsync("Work on it.");
                server.OnChat = _ => { step++; return Task.CompletedTask; };
                await run.ExecuteAsync();
                var calls = server.Take();
                string[] chats = [.. calls.Where(call => call.Kind == CountingServer.Chat).Select(call => call.Body!)];
                Assert.Equal(4, chats.Length);
                AssertEachStartsWithTheOneBefore(chats);
                Assert.Contains(chats, chat => Inputs(chat).Any(input => input.Contains(reports[0], StringComparison.Ordinal)));
                Assert.DoesNotContain(chats, chat => Inputs(chat).Any(input => input.Contains("waits 1:", StringComparison.Ordinal)));
                Assert.Single(calls, call => call.Kind == CountingServer.Count && Inputs(call.Body!).Any(input => input.Contains("waits 1:", StringComparison.Ordinal)));

                // Its own turn has the room, once the history is summarized.
                step = -1;
                Assert.True(await QueueAsync(fixture, wakes));
                await run.ExecuteAsync();
                Assert.Contains(reports[1], Inputs(Chats(server)[^1])[^1], StringComparison.Ordinal);
                Assert.False(await QueueAsync(fixture, wakes));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
