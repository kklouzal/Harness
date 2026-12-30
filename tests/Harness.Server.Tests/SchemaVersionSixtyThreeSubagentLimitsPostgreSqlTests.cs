using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 63 makes both subagent activity limits automatic where nobody chose them, and keeps every chosen one.</summary>
public sealed class SchemaVersionSixtyThreeSubagentLimitsPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeMakesOnlyLimitsNobodyEditedAutomatic()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema63-{Guid.NewGuid():N}", "Automatic limits");
        await TestDatabase.InitializeAsync(configuration, token);
        var freshCatalog = await CatalogAsync(cs);
        Assert.Equal("0/0", await LimitsAsync());

        await UpgradeAsync("");
        Assert.Equal("0/0", await LimitsAsync());
        // Saved with the numbers they had (the revision says so), and changed ones.
        await UpgradeAsync("UPDATE subagent_settings SET revision = 1;");
        Assert.Equal("4/8", await LimitsAsync());
        await UpgradeAsync("UPDATE subagent_settings SET active_children_per_agent = 16, active_members_per_team = 32, revision = 3;");
        Assert.Equal("16/32", await LimitsAsync());

        async Task UpgradeAsync(string edit)
        {
            await ExecuteAsync(cs, SubagentLimitsSchemaRollback.RestoreSchemaSixtyTwoSql + edit);
            for (var pass = 0; pass < 2; pass++)
            {
                await DatabaseInitializer.MigrateAsync(configuration, token);
                Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
                Assert.Equal(freshCatalog, await CatalogAsync(cs));
            }
        }

        Task<string> LimitsAsync() =>
            ScalarAsync<string>(cs, "SELECT active_children_per_agent || '/' || active_members_per_team FROM subagent_settings");
    }
}
