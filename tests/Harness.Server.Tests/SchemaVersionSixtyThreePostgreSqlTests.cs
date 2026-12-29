using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 63 adds the revision of a conversation's MCP selection and the note that tells an agent of a change.</summary>
public sealed class SchemaVersionSixtyThreePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeAddsTheSelectionRevisionOnceKeepsSelectionsAndCanBeUndone()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema63-{Guid.NewGuid():N}", "MCP selection revision");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);
        var server = Guid.NewGuid();
        const string selection = "SELECT string_agg(concat_ws(' ', conversation_id, server_id, enabled), ',') FROM mcp_conversation_servers";

        await ExecuteAsync(cs, McpSelectionRevisionSchemaRollback.RestoreSchemaSixtyTwoSql);
        await ExecuteAsync(cs, McpSelectionRevisionSchemaRollback.RestoreSchemaSixtyTwoSql);
        Assert.Equal(62, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        await ExecuteAsync(cs, """
            INSERT INTO mcp_servers(id, name, url, created_by_user_id) VALUES(@server, 'schema63', 'https://mcp.example/mcp', @owner);
            INSERT INTO mcp_conversation_servers(conversation_id, owner_user_id, server_id, enabled) VALUES(@conversation, @owner, @server, TRUE);
            """, ("owner", owner.Id), ("conversation", conversation.Id), ("server", server));
        var before = await ScalarAsync<string>(cs, selection);

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            Assert.Equal(before, await ScalarAsync<string>(cs, selection));
            // An older selection counts as settled long ago: its next save is the first revision.
            Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT harness_mcp_selection_revision(@conversation)", ("conversation", conversation.Id)));
        }
        await ExecuteAsync(cs, McpSelectionRevisionSchemaRollback.RestoreSchemaSixtyTwoSql);
        Assert.Equal(before, await ScalarAsync<string>(cs, selection));
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
    }
}
