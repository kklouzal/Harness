using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    /// <summary>/goal in the web app and on a channel (docs/commands.md, Goals): one of ChannelTransportPostgreSqlTests' groups, with its own schema.</summary>
    public sealed class GoalCommandCases
    {
        private static async Task WithAsync(Func<DatabaseApplicationFactory, HttpClient, CurrentUser, string, Task> test)
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"goal-{Guid.NewGuid():N}", "Goals"));
            var root = Directory.CreateTempSubdirectory("harness-goal-").FullName;
            try
            {
                await using var factory = CommandFactory(connectionString, owner, root);
                using var client = factory.CreateClient();
                await test(factory, client, owner, connectionString);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                Directory.Delete(root, recursive: true);
            }
        }

        // The goal in the conversation's live snapshot; null when the snapshot has no such field.
        private static async Task<JsonElement?> SnapshotAsync(HttpClient client, Guid conversation)
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await client.GetAsync($"/api/conversations/{conversation}/events", HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
            var named = false;
            while (await reader.ReadLineAsync(cancellation.Token) is { } line)
            {
                if (line.StartsWith("event: ", StringComparison.Ordinal)) named = line == "event: conversation-state";
                else if (named && line.StartsWith("data: ", StringComparison.Ordinal))
                    return JsonDocument.Parse(line[6..]).RootElement.TryGetProperty("goal", out var goal) ? goal.Clone() : null;
            }
            throw new InvalidOperationException("The stream ended without a snapshot.");
        }

        private static async Task<string> GoalAsync(HttpClient client, Guid conversation, string? arguments, string disposition = "command_goal")
        {
            var reply = await JsonAsync(await CommandAsync(client, conversation, "goal", arguments), HttpStatusCode.OK);
            Assert.Equal(("reply", disposition), (reply.GetProperty("outcome").GetString(), reply.GetProperty("disposition").GetString()));
            return reply.GetProperty("message").GetString()!;
        }

        private static async Task<Guid> TurnAsync(HttpClient client, Guid conversation, string arguments)
        {
            var admitted = await JsonAsync(await CommandAsync(client, conversation, "goal", arguments), HttpStatusCode.Accepted);
            Assert.Equal("turn", admitted.GetProperty("outcome").GetString());
            return admitted.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid();
        }

        [PostgreSqlFact]
        public Task TheWebSetsShowsPausesResumesReplacesAndEndsAGoal() => WithAsync(async (_, client, owner, cs) =>
        {
            var conversation = await PostgresTestSupport.CreateConversation(client);
            Assert.Equal("No goal is set. Send /goal followed by what you want done.", await GoalAsync(client, conversation.Id, null));
            Assert.StartsWith("No goal is set.", await GoalAsync(client, conversation.Id, "resume"), StringComparison.Ordinal);
            Assert.Null(await SnapshotAsync(client, conversation.Id));

            var run = await TurnAsync(client, conversation.Id, "All tests pass.\nKeep the old flag.");
            Assert.Equal(ConversationGoals.TurnText(new("All tests pass.\nKeep the old flag.")),
                await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run));
            var goal = (await SnapshotAsync(client, conversation.Id))!.Value;
            Assert.Equal(("All tests pass.\nKeep the old flag.", "active", 0, 50, false), (goal.GetProperty("text").GetString(), goal.GetProperty("status").GetString(),
                goal.GetProperty("followUps").GetInt32(), goal.GetProperty("maximumFollowUps").GetInt32(), goal.GetProperty("waiting").GetBoolean()));

            // While the turn works: a pause and a new goal are stored at once and start nothing.
            Assert.StartsWith("The goal is paused.", await GoalAsync(client, conversation.Id, "Pause"), StringComparison.Ordinal);
            Assert.StartsWith("The goal is active again. The agent goes on with it when this turn ends.", await GoalAsync(client, conversation.Id, "resume"), StringComparison.Ordinal);
            Assert.StartsWith("The goal is set. The agent goes on with it when this turn ends.", await GoalAsync(client, conversation.Id, "Only the parser tests pass."), StringComparison.Ordinal);
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@id", conversation.Id));

            // Stop pauses it; so does a Stop that comes when the turn has just ended.
            await JsonAsync(await client.PostAsync($"/api/runs/{run}/cancel", null), HttpStatusCode.OK);
            goal = (await SnapshotAsync(client, conversation.Id))!.Value;
            Assert.Equal(("Only the parser tests pass.", "paused", "Stopped."),
                (goal.GetProperty("text").GetString(), goal.GetProperty("status").GetString(), goal.GetProperty("reason").GetString()));
            run = await TurnAsync(client, conversation.Id, "resume");
            Assert.Contains("Go on with this goal:\n\nOnly the parser tests pass.", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run), StringComparison.Ordinal);
            await CompleteRunAsync(cs, run, owner.Id, conversation.Id, "Going on.");
            Assert.Equal("active", (await SnapshotAsync(client, conversation.Id))!.Value.GetProperty("status").GetString());
            await JsonAsync(await client.PostAsync($"/api/runs/{run}/cancel", null), HttpStatusCode.Conflict);
            Assert.Equal("paused", (await SnapshotAsync(client, conversation.Id))!.Value.GetProperty("status").GetString());

            Assert.Equal("The goal is ended.", await GoalAsync(client, conversation.Id, "stop"));
            Assert.Null(await SnapshotAsync(client, conversation.Id));
            Assert.StartsWith("No goal is set.", await GoalAsync(client, conversation.Id, null), StringComparison.Ordinal);
        });

        // What ends a tool call holds its run and then takes the conversation's key lock. A command that waits for the run must not be in its way:
        // the two would deadlock, and the command or the turn would fail.
        [PostgreSqlTheory]
        [InlineData("goal", "Only the parser tests pass.")]
        [InlineData("stop", null)]
        public Task ACommandThatWaitsForTheTurnLetsItsToolCallEnd(string command, string? arguments) => WithAsync(async (_, client, owner, cs) =>
        {
            var token = TestContext.Current.CancellationToken;
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = await TurnAsync(client, conversation.Id, "All tests pass.");
            await using var tool = new NpgsqlConnection(cs);
            await tool.OpenAsync(token);
            await using var ending = await tool.BeginTransactionAsync(token);
            Assert.Equal(run, await LockOrderAssertions.ScalarAsync(tool, $"SELECT id FROM runs WHERE id='{run}' FOR NO KEY UPDATE"));
            var reply = HttpStatusCode.Unused;
            var sent = await LockOrderAssertions.StartBlockedAsync(cs, tool.ProcessID, async () =>
            {
                using var response = await CommandAsync(client, conversation.Id, command, arguments);
                reply = response.StatusCode;
            });
            Assert.Equal(conversation.Id, await LockOrderAssertions.ScalarAsync(tool, $"SELECT id FROM conversations WHERE id='{conversation.Id}' FOR KEY SHARE NOWAIT"));
            await ending.CommitAsync(token);
            await sent.WaitAsync(TimeSpan.FromSeconds(30), token);
            Assert.Equal(HttpStatusCode.OK, reply);
        });

        [PostgreSqlFact]
        public Task AGoalCommandBetweenTwoTurnsOfAGoalStartsAtOnce() => WithAsync(async (_, client, owner, cs) =>
        {
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = await TurnAsync(client, conversation.Id, "All tests pass.");
            await CompleteRunAsync(cs, run, owner.Id, conversation.Id, "Going on.");
            await ExecuteAsync(cs, """
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at)
                SELECT gen_random_uuid(),owner_user_id,conversation_id,execution_scope_id,'goal',id,'[Harness goal]',clock_timestamp() FROM runs WHERE id=@id
                """, run);
            // An ordinary message waits for the follow-up; a new goal replaces it.
            await JsonAsync(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = "Hello." }), HttpStatusCode.Conflict);
            await TurnAsync(client, conversation.Id, "The page loads in 80 ms.");
            Assert.Equal(0L, await ScalarAsync<long>(cs, $"""
                SELECT count(*) FROM conversation_wakes wake WHERE wake.conversation_id=@id AND {ConversationWakeStore.AutonomousWakeSql}
                """, conversation.Id));
        });

        [PostgreSqlFact]
        public Task AChannelForOnePersonHasGoalsAndOneForSeveralHasNot() => WithAsync(async (factory, client, owner, cs) =>
        {
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var accountId = Guid.NewGuid();
            await InsertRoutingAsync(cs, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
            var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
            var worker = CreateInboxWorker(factory, inbox);
            var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
            async Task<Guid> ProcessAsync(string id, string text)
            {
                await inbox.ReceiveAsync(account, Envelope(id, "allowed", text), CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(receipt, CancellationToken.None);
                return receipt.Id;
            }
            Task<string> Response(Guid id) => ScalarAsync<string>(cs, "SELECT content FROM channel_outbox WHERE source_event_id=@id", id);

            var set = await ProcessAsync("set", "/goal The page loads in 80 ms.");
            var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE id=@id", set);
            Assert.StartsWith("[Harness command /goal · built-in]\nThe page loads in 80 ms.\n",
                await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run), StringComparison.Ordinal);
            await CompleteRunAsync(cs, run, owner.Id, conversation.Id, "Working on it.");
            var paused = await ProcessAsync("pause", "/goal pause");
            Assert.Equal("The goal is paused. /goal resume goes on with it.", await Response(paused));
            Assert.Equal("command_goal", await ScalarAsync<string>(cs, "SELECT disposition FROM channel_inbound_events WHERE id=@id", paused));
            Assert.NotEqual("failed", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", paused));
            Assert.Contains("Paused. Paused by you.", await Response(await ProcessAsync("show", "/goal")), StringComparison.Ordinal);

            await ExecuteAsync(cs, "UPDATE channel_bindings SET multi_user=TRUE WHERE owner_user_id=@id", owner.Id);
            Assert.Equal("A channel for several people cannot set a goal. Set it in the Harness web app.", await Response(await ProcessAsync("several", "/goal Something else.")));
            Assert.Equal("The page loads in 80 ms.", await ScalarAsync<string>(cs, "SELECT goal FROM conversation_goals WHERE conversation_id=@id", conversation.Id));
        });
    }
}
