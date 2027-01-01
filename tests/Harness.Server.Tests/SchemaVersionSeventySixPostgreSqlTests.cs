using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores the schema-75 catalog from schema 78: who has the task ledger (78), and schema 76, which only added the places of a person's own list order.
public static class ListOrderSchemaRollback
{
    internal const string Sql = TaskLedgerSchemaRollback.Sql + """
        DO $restore75$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 76 THEN RETURN; END IF;
            ALTER TABLE conversations DROP COLUMN list_position;
            ALTER TABLE projects DROP COLUMN list_position;
            ALTER TABLE project_branches DROP COLUMN list_position;
            UPDATE harness_schema_version SET version=75;
        END $restore75$;

        """;
}

/// <summary>Schema 76: every list keeps the order by latest activity until its owner moves something in it (ListOrder.SchemaSql).</summary>
public sealed class SchemaVersionSeventySixPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeHasTheCatalogOfAFreshInstallationAndLeavesEveryListInItsAutomaticOrder()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema76-{Guid.NewGuid():N}", "List order");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, ListOrderSchemaRollback.Sql);
        Assert.Equal(75, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        var agent = Guid.NewGuid();
        await ExecuteAsync(cs, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', '');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) SELECT gen_random_uuid(), @owner, @agent, 'Garden' FROM generate_series(1, 3);
            INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit) VALUES (gen_random_uuid(), @owner, 'Tools', 'main', 'ready', repeat('a', 40));
            """, ("agent", agent), ("owner", owner));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }
        Assert.All((await ConversationListEndpoints.PageAsync(cs, owner, null, null, 10, token)).Conversations, chat => Assert.Null(chat.Position));
        Assert.Null(Assert.Single(await new CodingStore(cs).ListProjectsAsync(owner, token)).Position);
    }
}
