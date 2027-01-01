using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationGoalDeclarationTests
{
    [Theory]
    [InlineData("Done.\n\nGoal met: all 41 tests pass", "met", "all 41 tests pass")]
    [InlineData("**Goal met:** the page loads in 80 ms.\n", "met", "the page loads in 80 ms.")]
    [InlineData("> _goal MET_: yes\n```\n", "met", "yes")]
    [InlineData("### Goal met", "met", null)]
    [InlineData("- **Goal blocked: I need the password of the test account.**", "blocked", "I need the password of the test account.")]
    [InlineData("`Goal blocked: which flag?`\n\n---", "blocked", "which flag?")]
    [InlineData("Goal met: x\nNow I go on.", null, null)]
    [InlineData("I will write \"Goal met: \" when it is met.", null, null)]
    [InlineData("The goal met resistance: none", null, null)]
    [InlineData("Goal metrics: 4", null, null)]
    [InlineData("", null, null)]
    [InlineData("\n\n---\n", null, null)]
    public void OnlyTheLastLineOfAReplyEndsAGoal(string reply, string? end, string? detail)
    {
        var declared = ConversationGoals.Declaration(reply);
        Assert.Equal(end, declared is { } value ? value.Met ? "met" : "blocked" : null);
        Assert.Equal(detail, declared?.Detail);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public void AGoalIsFollowedAtLeastOnceAndAtMostFiveHundredTimes(int followUps, bool valid) =>
        Assert.Equal(valid, RuntimeSettingsDefaults.IsValidGoalMaximumFollowUps(followUps));

    [Fact]
    public void TheLongestGoalAndLedgerFitOneEvent()
    {
        var parts = Enumerable.Range(1, TaskLedger.MaximumParts).Select(number => $"{new string('p', 20)}{number:D3} (ended, not checked)").ToList();
        var notice = ConversationGoals.Notice(new string('g', ConversationGoals.MaximumCharacters), parts, 500, 500);
        Assert.InRange(notice.Length, ConversationGoals.MaximumCharacters, ConversationGoals.MaximumNoticeCharacters);
        Assert.Contains("\"Goal met: \"", ConversationGoals.TurnText(new("x")), StringComparison.Ordinal);
    }
}

// What a turn's end does to a conversation's goal (docs/commands.md, Goals).
public sealed partial class SubagentStoreTests
{
    private const string GoalText = "All tests pass.";

    private static async Task SetGoal(Fixture f, bool told = true, bool resumes = false)
    {
        await using var connection = await f.Open();
        await using var transaction = await connection.BeginTransactionAsync(f.Token);
        await ConversationGoals.StartAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.ConversationId, f.Parent.Id, new(GoalText, resumes), told, f.Token);
        await transaction.CommitAsync(f.Token);
    }

    private static async Task<ConversationGoals.View?> GoalView(Fixture f)
    {
        await using var connection = await f.Open();
        return await ConversationGoals.ReadViewAsync(connection, null, f.Parent.OwnerUserId, f.Parent.ConversationId, f.Token);
    }

    // The agent ends its turn with this reply; the events that send it on.
    private static async Task<string[]> Reply(Fixture f, string reply)
    {
        await using var connection = await f.Open();
        await using var transaction = await connection.BeginTransactionAsync(f.Token);
        await using (var complete = new NpgsqlCommand("""
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                SELECT gen_random_uuid(),owner_user_id,conversation_id,id,COALESCE((SELECT max(run_sequence) FROM messages WHERE run_id=run.id),0)+1,'assistant',@reply
                FROM runs run WHERE id=@run;
            UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
            """, connection, transaction))
        {
            complete.Parameters.AddWithValue("run", f.Parent.Id);
            complete.Parameters.AddWithValue("reply", reply);
            await complete.ExecuteNonQueryAsync(f.Token);
        }
        await ConversationGoals.FinishTurnAsync(connection, transaction, f.Parent, f.Token);
        await transaction.CommitAsync(f.Token);
        await using var read = new NpgsqlCommand("SELECT content FROM conversation_wakes WHERE kind IN ('goal','ledger') AND source_id=@run", connection);
        read.Parameters.AddWithValue("run", f.Parent.Id);
        await using var reader = await read.ExecuteReaderAsync(f.Token);
        var sent = new List<string>();
        while (await reader.ReadAsync(f.Token)) sent.Add(reader.GetString(0));
        await reader.DisposeAsync();
        // A turn that goes on is not announced as complete.
        Assert.Equal(sent.Count > 0 ? 0L : 1L, await f.Scalar("SELECT count(*) FROM user_notification_events WHERE run_id=@run AND kind='turn_completed'"));
        return [.. sent];
    }

    [PostgreSqlFact]
    public Task AGoalAndTheLedgerSendOneEvent() => WithWorktrees(async (f, rig) =>
    {
        await Ledger(f, TwoParts);
        await SetGoal(f);
        var sent = Assert.Single(await Reply(f, "The parser is next."));
        Assert.StartsWith($"{ConversationGoals.NoticeHeader}\nThis is the user's current goal:\n\n{GoalText}\n\n", sent, StringComparison.Ordinal);
        Assert.Contains("These parts of your task ledger can go on: parser (ready to start).", sent, StringComparison.Ordinal);
        Assert.Contains(sent, await SendOn(f), StringComparison.Ordinal);

        // Met is met, whatever the ledger says, and the ledger does not go on by itself then.
        Assert.Empty(await Reply(f, "Done.\nGoal met: the tests pass"));
        Assert.Equal(("met", "the tests pass", 1), ((await GoalView(f))!.Status, (await GoalView(f))!.Reason, (await GoalView(f))!.FollowUps));
    });

    [PostgreSqlFact]
    public Task AGoalWaitsForWhateverElseGoesOnAndIsThenFollowed() => WithStore(async f =>
    {
        await SetGoal(f);
        var child = await f.Create();
        Assert.Empty(await Reply(f, "The subagent works on it."));
        Assert.True((await GoalView(f))!.Waiting);
        Assert.Equal(0, (await GoalView(f))!.FollowUps);

        // Its report starts the next turn, which ends in the same way: now nothing else goes on.
        await f.Complete(child, "It is done.");
        var report = await SendOn(f);
        Assert.Contains("It is done.", report, StringComparison.Ordinal);
        Assert.DoesNotContain(ConversationGoals.NoticeHeader, report, StringComparison.Ordinal);
        Assert.Single(await Reply(f, "Reading it."));
        Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));

        // A turn of the user in between replaces the event; the goal goes on after that turn.
        await f.NextParentRun();
        Assert.Equal(0L, await f.AutonomousWakes(f.Parent.ConversationId));
        Assert.Single(await Reply(f, "Yes, it is Tuesday."));
        Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
    });

    // A scheduled job's or a heartbeat's notice waits for the turn's end, so it comes just when the goal's event does. It is no turn.
    [PostgreSqlFact]
    public Task AScheduledNoticeBetweenTwoTurnsDoesNotReplaceTheGoalsEvent() => WithStore(async f =>
    {
        await SetGoal(f);
        Assert.Single(await Reply(f, "More to do."));
        await f.Execute("""
            INSERT INTO runs(id,owner_user_id,conversation_id,request_id,status,started_at,completed_at)
            VALUES(gen_random_uuid(),@owner,@conversation,@request,'succeeded',clock_timestamp(),clock_timestamp());
            """, ("request", CronDelivery.NoticeRequestId(Guid.NewGuid())));
        Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
        Assert.Contains(GoalText, await SendOn(f), StringComparison.Ordinal);
    });

    // The turn left the goal to a background command. A restart ends that command, and nobody else is there to go on.
    [PostgreSqlFact]
    public Task ABackgroundCommandThatARestartInterruptedSendsAnActiveGoalOn() => WithStore(async f =>
    {
        await SetGoal(f);
        var turn = new Child(f.Parent.Id, f.Parent.ConversationId);
        var job = await InsertJobAsync(f, turn, "running");
        Assert.Empty(await Reply(f, "The build runs."));
        await f.Execute("""
            UPDATE exec_jobs SET status='interrupted',completed_at=clock_timestamp(),process_settled_at=clock_timestamp() WHERE id=@job
            """, ("job", job));
        await EnqueueJobNoticeAsync(f, turn, job, "interrupted", 0);
        Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
        await f.Execute("UPDATE conversation_goals SET status='paused' WHERE conversation_id=@conversation");
        Assert.Equal(0L, await f.AutonomousWakes(f.Parent.ConversationId));
    });

    // A development server runs until someone ends it, so a goal that waited for its end would stand still.
    [PostgreSqlFact]
    public Task AServerInTheBackgroundDoesNotHoldAGoalUp() => WithStore(async f =>
    {
        await SetGoal(f);
        await InsertJobAsync(f, new Child(f.Parent.Id, f.Parent.ConversationId), "running", timeoutSeconds: -1);
        Assert.False((await GoalView(f))!.Waiting);
        Assert.Single(await Reply(f, "The server runs. The page is next."));
        Assert.Contains(GoalText, await SendOn(f), StringComparison.Ordinal);
    });

    // A goal that is set while a turn works starts when that turn ends. That turn was not given it, so it cannot end it.
    [PostgreSqlFact]
    public Task AGoalSetDuringATurnStartsAfterIt() => WithStore(async f =>
    {
        await SetGoal(f, told: false);
        Assert.Single(await Reply(f, "Goal met: another one"));
        Assert.Equal("active", (await GoalView(f))!.Status);
        Assert.Contains(GoalText, await SendOn(f), StringComparison.Ordinal);
        Assert.Empty(await Reply(f, "Goal blocked: which branch?"));
        Assert.Equal(("blocked", "which branch?"), ((await GoalView(f))!.Status, (await GoalView(f))!.Reason));
    });

    [PostgreSqlFact]
    public Task StopPausesAGoalAndRevokesItsEvent() => WithStore(async f =>
    {
        await SetGoal(f);
        Assert.Single(await Reply(f, "More to do."));
        await f.Execute("UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE conversation_id=@conversation");
        Assert.Equal(("paused", "Stopped."), ((await GoalView(f))!.Status, (await GoalView(f))!.Reason));
        Assert.Equal(0L, await f.AutonomousWakes(f.Parent.ConversationId));

        // Another message of the user does not wake it; resuming does, and counts from 0 again.
        await f.NextParentRun();
        Assert.Empty(await Reply(f, "Sure."));
        Assert.Equal("paused", (await GoalView(f))!.Status);
        await f.NextParentRun();
        await SetGoal(f, resumes: true);
        Assert.Equal(("active", 0), ((await GoalView(f))!.Status, (await GoalView(f))!.FollowUps));
        Assert.Single(await Reply(f, "Going on."));
    });

    [PostgreSqlFact]
    public Task AFailedTurnPausesAGoalUnlessHarnessContinuesTheTurn() => WithStore(async f =>
    {
        await SetGoal(f);
        // Interrupted: the event that resumes it is written in the same transaction, after the run's end.
        await f.Execute("""
            BEGIN;
            UPDATE runs SET status='failed',error='The server restarted.',completed_at=clock_timestamp() WHERE id=@run;
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,execution_scope_id)
                SELECT gen_random_uuid(),owner_user_id,conversation_id,'runtime',id,'[Harness run interrupted]',clock_timestamp(),execution_scope_id FROM runs WHERE id=@run;
            COMMIT;
            """);
        Assert.Equal("active", (await GoalView(f))!.Status);
        await f.NextParentRun();
        await f.Execute("UPDATE runs SET status='failed',error='The provider refused the request.',completed_at=clock_timestamp() WHERE id=@run");
        Assert.Equal(("paused", "The last turn failed: The provider refused the request."), ((await GoalView(f))!.Status, (await GoalView(f))!.Reason));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM user_notification_events WHERE run_id=@run AND kind='turn_failed'"));

        // Clear context ends it with the history it is about.
        await f.Execute("UPDATE execution_scopes SET context_reset_at=clock_timestamp() WHERE conversation_id=@conversation");
        Assert.Null(await GoalView(f));
    });

    [PostgreSqlFact]
    public Task ARewindPastTheTurnThatSetAGoalEndsIt() => WithStore(async f =>
    {
        await SetGoal(f);
        Assert.Single(await Reply(f, "More to do."));
        await f.Execute("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@run");
        Assert.Null(await GoalView(f));
        Assert.Equal(0L, await f.AutonomousWakes(f.Parent.ConversationId));
        await f.NextParentRun();
        Assert.Empty(await Reply(f, "Hello."));
    });

    [PostgreSqlFact]
    public Task PlanModePausesAGoal() => WithWorktrees(async (f, rig) =>
    {
        await SetGoal(f);
        await f.Execute("UPDATE coding_conversations SET mode='plan' WHERE conversation_id=@conversation");
        Assert.Empty(await Reply(f, "The plan is ready."));
        Assert.Equal("paused", (await GoalView(f))!.Status);
        Assert.StartsWith("Plan mode is on.", (await GoalView(f))!.Reason, StringComparison.Ordinal);
    });
}

// The model calls a goal makes, and what each of them sends.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerGoalCases
    {
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        private static async Task SetAsync(Fixture fixture, CountingRun run, string goal)
        {
            await run.QueueAsync(ConversationGoals.TurnText(new(goal)));
            await StoreAsync(fixture, goal);
        }

        // For the turn that is queued.
        private static async Task StoreAsync(Fixture fixture, string goal)
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            await using var turn = new NpgsqlCommand("SELECT id FROM runs WHERE conversation_id=@conversation AND status='queued'", connection, transaction);
            turn.Parameters.AddWithValue("conversation", fixture.ConversationId);
            await ConversationGoals.StartAsync(connection, transaction, fixture.UserId, fixture.ConversationId, (Guid)(await turn.ExecuteScalarAsync(Token))!, new(goal), true, Token);
            await transaction.CommitAsync(Token);
        }

        private static async Task<ConversationGoals.View> ViewAsync(Fixture fixture)
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(Token);
            return (await ConversationGoals.ReadViewAsync(connection, null, fixture.UserId, fixture.ConversationId, Token))!;
        }

        // Runs what the scheduler starts by itself until nothing is due; how many turns that were.
        private static async Task<int> GoOnAsync(Fixture fixture, CountingRun run, int most = 20)
        {
            var turns = 0;
            while (await run.Wakes!.TryQueueDueRunAsync(fixture.UserId, fixture.ConversationId, ProviderTypes.TensorFold, null, DateTime.UtcNow.AddSeconds(1), Token) is not null)
            {
                Assert.True(turns++ < most, "The goal goes on without end.");
                await run.ExecuteAsync();
            }
            return turns;
        }

        // The replies in order (the last one repeats), after the fixture's own first turn.
        private static async Task WithAsync(string[] replies, Func<Fixture, CountingServer, CountingRun, Task> test)
        {
            var fixture = await CreateFixture();
            using var signal = new ConversationWakeSignal();
            try
            {
                var server = new CountingServer(call => call == 1 ? TextStream("Hello.") : replies[Math.Min(call - 2, replies.Length - 1)]);
                var run = await CountingRun.CreateAsync(fixture, server);
                run.Wakes = new(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), signal);
                await run.ExecuteAsync();
                await test(fixture, server, run);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        private static string[] Chats(CountingServer server) =>
            [.. server.Take().Where(call => call.Kind == CountingServer.Chat).Select(call => call.Body!)];

        [PostgreSqlFact]
        public Task AGoalMetInItsFirstReplyCostsNoOtherCall() => WithAsync([TextStream("It is fixed.\n\n**Goal met:** the tests pass."), TextStream("You are welcome.")],
            async (fixture, server, run) =>
            {
                var before = Chats(server);
                Assert.DoesNotContain(ConversationGoals.NoticeHeader, string.Concat(before), StringComparison.Ordinal);
                Assert.DoesNotContain("Main goal, set by", string.Concat(before), StringComparison.Ordinal);
                await SetAsync(fixture, run, "All tests pass.");
                await run.ExecuteAsync();
                Assert.Equal(0, await GoOnAsync(fixture, run));
                var goal = Assert.Single(Chats(server));
                Assert.Equal(("met", "the tests pass.", 0), ((await ViewAsync(fixture)).Status, (await ViewAsync(fixture)).Reason, (await ViewAsync(fixture)).FollowUps));

                // Before, with and after the goal, each request is the one before it with messages added.
                await run.QueueAsync("Thank you.");
                await run.ExecuteAsync();
                AssertEachStartsWithTheOneBefore([.. before, goal, Assert.Single(Chats(server))]);
            });

        [PostgreSqlFact]
        public Task AGoalMetAfterOneFollowUpCostsThatOneCall() => WithAsync([TextStream("The first half is done."), TextStream("Goal met: both halves are done."), TextStream("Bye.")],
            async (fixture, server, run) =>
            {
                var before = Chats(server);
                await SetAsync(fixture, run, "Both halves are done.");
                await run.ExecuteAsync();
                Assert.Equal(1, await GoOnAsync(fixture, run));
                var chats = Chats(server);
                Assert.Equal(2, chats.Length);
                using (var body = JsonDocument.Parse(chats[1]))
                    Assert.Contains($"{ConversationGoals.NoticeHeader}\nThis is the user's current goal:\n\nBoth halves are done.\n\n",
                        RequestMessages(body.RootElement).Last().GetProperty("content").GetString(), StringComparison.Ordinal);
                Assert.Equal(("met", 1), ((await ViewAsync(fixture)).Status, (await ViewAsync(fixture)).FollowUps));
                // Only the turn that met it tells the user.
                Assert.Equal(1L, await SchemaVersionFivePostgreSqlTests.ScalarAsync<long>(fixture.ConnectionString, """
                    SELECT count(*) FROM user_notification_events event JOIN runs run ON run.id=event.run_id
                    WHERE event.kind='turn_completed' AND run.conversation_id=@id AND run.created_at>(SELECT min(created_at) FROM runs WHERE conversation_id=@id)
                    """, ("id", fixture.ConversationId)));
                await run.QueueAsync("Thank you.");
                await run.ExecuteAsync();
                AssertEachStartsWithTheOneBefore([.. before, .. chats, Assert.Single(Chats(server))]);
            });

        // Codex and Claude Code run their own tools and keep their own context; the end of their turn is the same.
        [PostgreSqlFact]
        public async Task ANativeProviderIsSentOnInTheSameWay()
        {
            var fixture = await CreateFixture();
            using var signal = new ConversationWakeSignal();
            using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request.")));
            var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), signal);
            var sent = new List<string>();
            var executor = new DelegateTurnExecutor((_, request, _) =>
            {
                sent.Add(string.Join('\n', request.Messages.Select(message => message.Content)));
                var reply = sent.Count == 1 ? "The first half is done." : "Goal met: both halves are done.";
                return Task.FromResult(new HarnessTurnResult("thread", "turn", reply, null, [], new HarnessTurnUsage(null, null, null),
                    HarnessFinishReason.Completed, [new HarnessOutputItem(false, reply)]));
            });
            async Task RunAsync() => await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client,
                (await RunWorker.ClaimAsync(fixture.ConnectionString))!, providerTurnExecutor: executor, conversationWakeStore: wakes,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
            Task<ConversationWakeQueuedRun?> NextAsync() =>
                wakes.TryQueueDueRunAsync(fixture.UserId, fixture.ConversationId, ProviderTypes.Codex, null, DateTime.UtcNow.AddSeconds(1), Token);
            try
            {
                await ConfigureCodexProvider(fixture);
                await StoreAsync(fixture, "Both halves are done.");
                await RunAsync();
                Assert.NotNull(await NextAsync());
                await RunAsync();
                Assert.Null(await NextAsync());
                Assert.Equal(2, sent.Count);
                Assert.Contains($"{ConversationGoals.NoticeHeader}\nThis is the user's current goal:\n\nBoth halves are done.", sent[1], StringComparison.Ordinal);
                Assert.Equal(("met", 1), ((await ViewAsync(fixture)).Status, (await ViewAsync(fixture)).FollowUps));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public Task AnAgentThatDoesNothingIsSentOnTwice() => WithAsync([TextStream("I am waiting.")], async (fixture, server, run) =>
        {
            Chats(server);
            await SetAsync(fixture, run, "All tests pass.");
            await run.ExecuteAsync();
            Assert.Equal(2, await GoOnAsync(fixture, run));
            Assert.Equal(3, Chats(server).Length);
            Assert.Equal(("paused", "The agent was sent on 2 times in a row and did nothing."), ((await ViewAsync(fixture)).Status, (await ViewAsync(fixture)).Reason));
        });

        [PostgreSqlFact]
        public async Task AGoalPausesAfterTheMostFollowUps()
        {
            var works = Enumerable.Range(1, 20).SelectMany(number => new[]
                { ToolStream($"call-{number}", ExecTool.Name, "{\"command\":\"printf x\"}"), TextStream($"Step {number} is done.") }).ToArray();
            await WithAsync(works, async (fixture, server, run) =>
            {
                Chats(server);
                await ExecuteAsync(fixture.ConnectionString, "UPDATE runtime_settings SET goal_maximum_follow_ups=3 WHERE @id IS NOT NULL", fixture.RunId);
                try
                {
                    await SetAsync(fixture, run, "All tests pass.");
                    await run.ExecuteAsync();
                    Assert.Equal(3, await GoOnAsync(fixture, run));
                    var chats = Chats(server);
                    Assert.Equal(8, chats.Length);
                    AssertEachStartsWithTheOneBefore(chats);
                    Assert.Equal(("paused", "The agent was sent on 3 times and the goal is not met."), ((await ViewAsync(fixture)).Status, (await ViewAsync(fixture)).Reason));
                }
                finally { await ExecuteAsync(fixture.ConnectionString, "UPDATE runtime_settings SET goal_maximum_follow_ups=50 WHERE @id IS NOT NULL", fixture.RunId); }
            });
        }
    }
}
