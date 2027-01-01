using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores schema 74 from schema 77: what came after (76 and 77), and schema 75 (ProviderUsage.SchemaSql): two columns, and Use for as the one word it was. A combination
// the word cannot say keeps what it says of it; TensorFold had no setting.
public static class ProviderPurposesSchemaRollback
{
    internal const string Sql = ListOrderSchemaRollback.Sql + """
        DO $restore74$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 75 THEN RETURN; END IF;
            UPDATE providers SET configuration = configuration - 'useFor' - 'embeddingModel' - 'rerankingModel' ||
                CASE WHEN type = 'tensorfold' OR NOT configuration ? 'useFor' THEN '{}'::jsonb
                     ELSE jsonb_build_object('useFor', CASE
                        WHEN configuration->'useFor' @> '["conversations", "embeddings"]' THEN 'both'
                        WHEN configuration->'useFor' ? 'conversations' THEN 'conversations'
                        WHEN configuration->'useFor' ? 'embeddings' THEN 'embeddings'
                        ELSE 'reranking' END) END;
            ALTER TABLE providers DROP COLUMN embedding_space_changed_at, DROP COLUMN embedding_previous_dimensions;
            UPDATE harness_schema_version SET version=74;
        END $restore74$;

        """;
}

/// <summary>Schema 75: providers used for several purposes. What each old value becomes is tested in ProviderRegistryTests.</summary>
public sealed class SchemaVersionSeventyFivePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeHasTheCatalogOfAFreshInstallation()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema75-{Guid.NewGuid():N}", "Purposes");
        await TestDatabase.InitializeAsync(configuration, token);
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, ProviderPurposesSchemaRollback.Sql);
        Assert.Equal(74, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE jsonb_typeof(configuration->'useFor') <> 'string'"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM providers WHERE jsonb_typeof(configuration->'useFor') <> 'array'"));
        }
    }
}
