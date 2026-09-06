using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CompletedOutputPersistencePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task CompletedPrefixPreservesOrderAndReplaysWithoutDuplicatingOutput()
    {
        await WithRunAsync(async (connectionString, claim, token) =>
        {
            HarnessOutputItem[] output = [new(false, "First bubble"), new(true, "Private reasoning"), new(false, "Next bubble")];
            Assert.Equal(4, await CompletedOutputPersistence.PersistAsync(connectionString, claim, 1, output, token));
            // Repeating an unacknowledged prefix must recognize its durable rows.
            var replayed = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                CompletedOutputPersistence.PersistAsync(connectionString, claim, 1, output, token)));
            Assert.All(replayed, next => Assert.Equal(4, next));
            Assert.Equal(5, await CompletedOutputPersistence.PersistAsync(connectionString, claim, 1,
                [.. output, new(false, "Later bubble")], token));
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand("""
                SELECT content,run_sequence FROM messages WHERE run_id=@run
                UNION ALL SELECT content,run_sequence FROM reasoning_messages WHERE run_id=@run
                ORDER BY run_sequence;
                """, connection);
            command.Parameters.AddWithValue("run", claim.Id);
            await using var reader = await command.ExecuteReaderAsync(token);
            string[] expected = [.. output.Select(item => item.Content), "Later bubble"];
            for (var index = 0; index < expected.Length; index++)
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(expected[index], reader.GetString(0));
                Assert.Equal(index + 1, reader.GetInt32(1));
            }
            Assert.False(await reader.ReadAsync(token));
        });
    }

    [PostgreSqlFact]
    public async Task ConflictingPrefixAndWrongRunIdentityFailWithoutWritingNewOutput()
    {
        await WithRunAsync(async (connectionString, claim, token) =>
        {
            await CompletedOutputPersistence.PersistAsync(connectionString, claim, 1, [new(false, "Original")], token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => CompletedOutputPersistence.PersistAsync(
                connectionString, claim, 1, [new(false, "Changed"), new(false, "Must not land")], token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => CompletedOutputPersistence.PersistAsync(
                connectionString, claim, 1, [new(true, "Original")], token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => CompletedOutputPersistence.PersistAsync(
                connectionString, claim with { OwnerUserId = Guid.NewGuid() }, 2, [new(false, "Wrong owner")], token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => CompletedOutputPersistence.PersistAsync(
                connectionString, claim with { ConversationId = Guid.NewGuid() }, 2, [new(false, "Wrong conversation")], token));
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand("SELECT count(*) FROM messages WHERE run_id=@run", connection);
            command.Parameters.AddWithValue("run", claim.Id);
            Assert.Equal(1L, await command.ExecuteScalarAsync(token));
            command.CommandText = "UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run";
            await command.ExecuteNonQueryAsync(token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => CompletedOutputPersistence.PersistAsync(
                connectionString, claim, 2, [new(false, "After completion")], token));
        });
    }

    [PostgreSqlFact]
    public async Task CommitRejectionLeavesNoPrefixAndPreservesOriginalFailure()
    {
        await WithRunAsync(async (connectionString, claim, token) =>
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            // A deferred trigger models a genuine failure after every INSERT
            // succeeded. It is fixture-scoped and only rejects this test's run.
            var suffix = Guid.NewGuid().ToString("N");
            var function = $"test_ledger_commit_{suffix}";
            var trigger = $"test_ledger_commit_trigger_{suffix}";
            await using var command = new NpgsqlCommand($"""
                CREATE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.run_id = '{claim.Id}'::uuid THEN
                        RAISE EXCEPTION 'fixture deferred commit rejection';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER {trigger} AFTER INSERT ON messages
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {function}();
                """, connection);
            await command.ExecuteNonQueryAsync(token);
            try
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => CompletedOutputPersistence.PersistAsync(
                    connectionString, claim, 1, [new(false, "Never committed")], token));
                Assert.Contains("fixture deferred commit rejection", error.Message);
                command.CommandText = "SELECT count(*) FROM messages WHERE run_id=@run";
                command.Parameters.AddWithValue("run", claim.Id);
                Assert.Equal(0L, await command.ExecuteScalarAsync(token));
            }
            finally
            {
                command.CommandText = $"DROP TRIGGER {trigger} ON messages; DROP FUNCTION {function}();";
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
            Assert.Equal(2, await CompletedOutputPersistence.PersistAsync(connectionString, claim,
                1, [new(false, "Retry after rollback")], token));
        });
    }

    private static async Task WithRunAsync(Func<string, RunWorker.RunClaim, CancellationToken, Task> test)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"ledger-output-{Guid.NewGuid():N}", "Ledger output");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            var run = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var seed = new NpgsqlCommand("""
                INSERT INTO agents (id,owner_user_id,name,system_prompt) VALUES (@agent,@owner,'Output','Test');
                INSERT INTO conversations (id,owner_user_id,agent_id,title) VALUES (@conversation,@owner,@agent,'Output');
                INSERT INTO runs (id,owner_user_id,conversation_id,status,started_at)
                    VALUES (@run,@owner,@conversation,'running',clock_timestamp());
                """, connection);
            seed.Parameters.AddWithValue("owner", owner.Id);
            seed.Parameters.AddWithValue("agent", agent);
            seed.Parameters.AddWithValue("conversation", conversation);
            seed.Parameters.AddWithValue("run", run);
            await seed.ExecuteNonQueryAsync(token);
            await test(connectionString, new RunWorker.RunClaim(run, owner.Id, conversation, provider.Id,
                provider.Name, provider.Type, provider.BaseUrl, provider.Model, null,
                provider.RequestTimeout, AgentId: agent), token);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }
}
