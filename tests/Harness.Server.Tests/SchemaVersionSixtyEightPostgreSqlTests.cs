using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 68 marks the jobs that a turn ended to wait for (docs/execution.md "Starting a call in the background").</summary>
public sealed class SchemaVersionSixtyEightPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeKeepsEveryJobAndNoTurnWaitsForOne()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema68-{Guid.NewGuid():N}", "Background starts");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);

        await ExecuteAsync(cs, SchemaSixtyFiveRestore.Sql);
        await ExecuteAsync(cs, SchemaSixtyFiveRestore.Sql);
        Assert.Equal(65, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        var (run, job) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,exit_code,requested_at,started_at,completed_at)
                SELECT @job,@owner,agent_id,id,@run,1,1,'call','make','succeeded',0,now(),now(),clock_timestamp() FROM conversations WHERE id=@conversation;
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,timeout_policy,timeout_seconds,status,moved)
                SELECT @job,@owner,agent_id,id,@run,@job,'make','default',60,'queued',true FROM conversations WHERE id=@conversation;
            """, ("run", run), ("job", job), ("owner", owner.Id), ("conversation", conversation.Id));

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }

        Assert.True(await ScalarAsync<bool>(cs, $"SELECT moved AND NOT yielded FROM exec_jobs WHERE id='{job}'"));
    }
}
