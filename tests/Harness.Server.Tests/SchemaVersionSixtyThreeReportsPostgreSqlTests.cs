using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 63 lets reports and agents' messages be stored whole, keeps what is waiting, and adds a conversation's goal.</summary>
public sealed class SchemaVersionSixtyThreeReportsPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeKeepsAWaitingReportAndEndsWithTheFreshCatalog()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema63-{Guid.NewGuid():N}", "Whole reports");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);

        // Each part's rollback also runs after the others, and again.
        for (var pass = 0; pass < 2; pass++)
            await ExecuteAsync(cs, GoalSchemaRollback.RestoreSchemaSixtyTwoSql + LongReportSchemaRollback.RestoreSchemaSixtyTwoSql);
        Assert.Equal(62, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await ExecuteAsync(cs, """
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,execution_scope_id)
                SELECT gen_random_uuid(),@owner,@conversation,'subagent',gen_random_uuid(),'Report.',clock_timestamp(),id
                FROM execution_scopes WHERE conversation_id=@conversation;
            """, ("owner", owner.Id), ("conversation", conversation.Id));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }
        Assert.Equal("Report.", await ScalarAsync<string>(cs,
            "SELECT content FROM conversation_wakes WHERE delivered_at IS NULL AND offered_run_id IS NULL AND part_ends IS NULL AND part_run_id IS NULL"));
        await ExecuteAsync(cs, "UPDATE conversation_wakes SET content=repeat('漢',300000)||E'.\n'");
    }
}
