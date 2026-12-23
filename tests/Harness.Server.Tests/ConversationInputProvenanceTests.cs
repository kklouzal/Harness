using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationInputProvenanceTests
{
    [PostgreSqlFact]
    public async Task AppendOriginsSurviveFragmentsButDoNotAuthorizeLaterEdits()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var token = TestContext.Current.CancellationToken;
        var configuration = PostgresTestSupport.Configuration(cs, $"input-origin-{Guid.NewGuid():N}", "Input origin owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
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
            Assert.Equal("7:80007:internal_wake", await Sql(
                "SELECT start_offset || ':' || end_offset || ':' || origin FROM conversation_input_appends WHERE message_id=@message"));
            var scope = Assert.IsType<Guid>(await Sql("SELECT execution_scope_id FROM runs WHERE id=@run"));
            async Task<string> Read(int offset, bool project = true)
            {
                await using var transaction = await connection.BeginTransactionAsync(token);
                var source = await SkillLearningStore.ReadSourceAsync(connection, transaction, scope,
                    new("message", message, DateTime.UtcNow, ""), token, offset, project);
                return source!.Value.Content;
            }
            // The text the server appended is no evidence of what the person asked for, in the first fragment or in a
            // later one, whose spans count from its own start.
            Assert.Equal("user_request: α🙂Start", await Read(0));
            Assert.Equal("user_request: ", await Read(8192));
            Assert.StartsWith("user_request: α🙂Startwww", await Read(0, project: false));
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await ConversationInputMutation.MarkAppendAsync(connection, transaction, "user_steering", "test-steering", token);
                await Sql("UPDATE messages SET content=content||' Also count them.' WHERE id=@message", transaction);
                await transaction.CommitAsync(token);
            }
            Assert.Equal(0L, await Sql("SELECT evidence_epoch FROM execution_scopes WHERE conversation_id=@conversation"));
            Assert.Equal("user_request:  Also count them.", await Read(80007));
            // An ordinary prefix-extending edit is still a correction. The earlier
            // transaction's append identity must never leak into this mutation.
            await Sql("UPDATE messages SET content=content||' corrected' WHERE id=@message");
            Assert.Equal(1L, await Sql("SELECT evidence_epoch FROM execution_scopes WHERE conversation_id=@conversation"));
            Assert.Equal(0L, await Sql("SELECT count(*) FROM conversation_input_appends WHERE message_id=@message"));
            Assert.StartsWith("user_request: α🙂Startwww", await Read(0));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
