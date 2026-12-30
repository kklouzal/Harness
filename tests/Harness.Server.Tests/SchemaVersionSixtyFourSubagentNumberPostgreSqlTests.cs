using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 64 gives agents and conversations a number of subagents, and a context window the number its prompt began with.</summary>
public sealed class SchemaVersionSixtyFourSubagentNumberPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeKeepsEveryAgentAutomaticAndEverySentPromptAsItIs()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema64-{Guid.NewGuid():N}", "Number of subagents");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var before = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);
        Task<string> InPrompt(Guid conversation) =>
            ScalarAsync<string>(cs, $"SELECT COALESCE(prompt_subagent_number::text,'not sent') FROM execution_scopes WHERE conversation_id='{conversation}'");
        // A window that has not sent a prompt has no number yet.
        Assert.Equal("not sent", await InPrompt(before.Id));

        await ExecuteAsync(cs, SchemaSixtyThreeRestore.Sql);
        await ExecuteAsync(cs, SchemaSixtyThreeRestore.Sql);
        Assert.Equal(63, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }

        // A window from before keeps the prompt without a number, whatever is chosen now; a new one takes the number of its first prompt.
        Assert.Equal("-1", await InPrompt(before.Id));
        Assert.Equal("not sent", await InPrompt((await PostgresTestSupport.CreateConversation(client)).Id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM agents WHERE subagent_number<>-1"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversations WHERE subagent_number IS NOT NULL"));
    }
}
