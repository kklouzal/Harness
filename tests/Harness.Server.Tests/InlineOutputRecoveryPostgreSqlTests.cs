using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class InlineOutputRecoveryPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task UnacceptedOutputIsRecoveredInOrderButCommittedAcceptanceIsNotDuplicated()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"inline-recovery-{Guid.NewGuid():N}", "Inline recovery");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, token))!;
            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            var run = Guid.NewGuid();
            var execution = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents (id,owner_user_id,name,system_prompt)
                VALUES (@agent,@owner,'Recovery','Test');
                INSERT INTO conversations (id,owner_user_id,agent_id,title)
                VALUES (@conversation,@owner,@agent,'Recovery');
                INSERT INTO runs (id,owner_user_id,conversation_id,status,started_at)
                VALUES (@run,@owner,@conversation,'running',clock_timestamp());
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", run);
                await seed.ExecuteNonQueryAsync(token);
            }
            var claim = new RunWorker.RunClaim(run, owner.Id, conversation, provider.Id,
                provider.Name, provider.Type, provider.BaseUrl, provider.Model, null,
                provider.RequestTimeout, AgentId: agent);
            HarnessOutputItem[] output = [new(false, "Before tool"), new(true, "Reasoning"), new(false, "Plan")];
            await RunWorker.PersistUnacceptedInlineOutputAsync(
                connectionString, claim, execution, 1, output, token);
            await using (var read = new NpgsqlCommand("""
                SELECT content,run_sequence FROM messages WHERE run_id=@run
                UNION ALL SELECT content,run_sequence FROM reasoning_messages WHERE run_id=@run
                ORDER BY run_sequence;
                """, connection))
            {
                read.Parameters.AddWithValue("run", run);
                await using var reader = await read.ExecuteReaderAsync(token);
                foreach (var item in output)
                {
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal(item.Content, reader.GetString(0));
                }
                Assert.False(await reader.ReadAsync(token));
            }
            // The same stable execution identity denotes an accepted transaction,
            // including one whose commit response was lost to its caller.
            await using (var accepted = new NpgsqlCommand("""
                INSERT INTO tool_executions (id,owner_user_id,agent_id,conversation_id,run_id,
                    sequence,run_sequence,provider_call_id,provider_turn_id,provider_tool_name,
                    provider_arguments_json,command,status)
                VALUES (@execution,@owner,@agent,@conversation,@run,1,4,'call',gen_random_uuid(),
                    'exec','{}','test','pending');
                """, connection))
            {
                accepted.Parameters.AddWithValue("execution", execution);
                accepted.Parameters.AddWithValue("owner", owner.Id);
                accepted.Parameters.AddWithValue("agent", agent);
                accepted.Parameters.AddWithValue("conversation", conversation);
                accepted.Parameters.AddWithValue("run", run);
                await accepted.ExecuteNonQueryAsync(token);
            }
            await RunWorker.PersistUnacceptedInlineOutputAsync(
                connectionString, claim, execution, 1, output, token);
            await using var count = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM messages WHERE run_id=@run)
                     + (SELECT count(*) FROM reasoning_messages WHERE run_id=@run);
                """, connection);
            count.Parameters.AddWithValue("run", run);
            Assert.Equal(3L, await count.ExecuteScalarAsync(token));
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                RunWorker.PersistUnacceptedInlineOutputAsync(connectionString, claim,
                    Guid.NewGuid(), 5, output, cancelled.Token));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }
}
