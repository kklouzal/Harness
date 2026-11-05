using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalBoundaryFailureTests
{
    [PostgreSqlFact]
    public async Task RunWarningPreservesFirstFailureWithoutFailingMainWork()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var connectionString = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"goal-warning-{Guid.NewGuid():N}", "Goal warning owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var conversation = Guid.NewGuid();
            var run = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Warning','Work.');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Warning');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
                    VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", Guid.NewGuid());
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", run);
                await seed.ExecuteNonQueryAsync(token);
            }
            var claim = new RunWorker.RunClaim(run, owner.Id, conversation, provider.Id,
                provider.Name, provider.Type, provider.BaseUrl, provider.Model, null, provider.RequestTimeout);
            await GoalLedgerRunWarnings.RecordAsync(connectionString, claim with { OwnerUserId = Guid.NewGuid() }, "Wrong owner", null, token);
            await GoalLedgerRunWarnings.RecordAsync(connectionString, claim, new string('x', 2000), null, token);
            await GoalLedgerRunWarnings.RecordAsync(connectionString, claim, "Later failure", null, token);
            await TestDatabase.InitializeAsync(configuration);
            await using var verify = new NpgsqlCommand("SELECT status,error,goal_ledger_error FROM runs WHERE id=@run", connection);
            verify.Parameters.AddWithValue("run", run);
            await using var reader = await verify.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("running", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.InRange(reader.GetString(2).Length, 1, 1000);
            Assert.StartsWith("xxxx", reader.GetString(2), StringComparison.Ordinal);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }
}
