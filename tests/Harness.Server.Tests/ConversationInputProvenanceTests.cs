using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationInputProvenanceTests
{
    [PostgreSqlFact]
    public async Task AppendOriginsSurviveFragmentsAndHistoricalExpansionButDoNotAuthorizeLaterEdits()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var token = TestContext.Current.CancellationToken;
        var configuration = PostgresTestSupport.Configuration(cs, $"input-origin-{Guid.NewGuid():N}", "Input origin owner");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        var message = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            async Task<object?> Sql(string sql, NpgsqlTransaction? transaction = null)
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("run", run);
                command.Parameters.AddWithValue("message", message);
                return await command.ExecuteScalarAsync(token);
            }
            await Sql("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Origin agent','Be precise');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Origins');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(@message,@owner,@conversation,@run,0,'user','α🙂Start');
                """);
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await ConversationInputMutation.MarkAppendAsync(connection, transaction, "internal_wake", "test-receipt", token);
                await Sql("UPDATE messages SET content=content||repeat('w',80000) WHERE id=@message", transaction);
                Assert.Equal("", await Sql("SELECT current_setting('harness.input_origin',true)", transaction));
                await transaction.CommitAsync(token);
            }
            Assert.Equal(0L, await Sql("SELECT evidence_epoch FROM execution_scopes WHERE conversation_id=@conversation"));
            var store = new GoalLedgerStore(configuration);
            Task<GoalLedgerObservationSource> Begin() => store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var first = await Begin();
            var firstEvent = Assert.Single(first.Events);
            Assert.Equal(new GoalLedgerInputSpan(7, 80007, "internal_wake"), Assert.Single(firstEvent.Origins));
            Assert.True(first.HasMoreEvents);
            await store.ApplyAsync(first, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
            var next = await Begin();
            var nextEvent = Assert.Single(next.Events);
            Assert.Equal(firstEvent.Content.EnumerateRunes().Count(), nextEvent.Offset);
            Assert.Equal(firstEvent.Origins, nextEvent.Origins);
            await store.ApplyAsync(next, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
            await Sql("""
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,@run,1,'assistant','Current progress');
                """);
            var current = await Begin();
            var expanded = await store.ExpandAsync(current, owner.Id, conversation,
                new PersistentGoalContextRequestException([message.ToString()], null), token);
            var historical = Assert.Single(expanded.ContextEvidence);
            Assert.Equal(firstEvent.Origins, historical.Origins);
            Assert.Equal(current.InputCursor, expanded.InputCursor);
            using var payload = JsonDocument.Parse(GoalLedgerObserver.CreatePayload(expanded.PreviousLedger,
                expanded.Events, false, expanded.PersistentState, expanded.ContextEvidence));
            Assert.Equal("internal_wake", payload.RootElement.GetProperty("contextEvidence")[0]
                .GetProperty("origins")[0].GetProperty("origin").GetString());
            await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(expanded, owner.Id,
                conversation, new PersistentGoalContextRequestException([message.ToString()], null), token));
            // An ordinary prefix-extending edit is still a correction. The earlier
            // transaction's append identity must never leak into this mutation.
            await Sql("UPDATE messages SET content=content||' corrected' WHERE id=@message");
            Assert.Equal(1L, await Sql("SELECT evidence_epoch FROM execution_scopes WHERE conversation_id=@conversation"));
            Assert.Equal(0L, await Sql("SELECT count(*) FROM conversation_input_appends WHERE message_id=@message"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyAsync(expanded, owner.Id,
                conversation, GoalLedgerTestDelta.Empty, null, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
