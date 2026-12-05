using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>The overlap observation is stored with the voice receipt in schema 48.</summary>
public sealed class SchemaVersionFortyEightPostgreSqlTests
{
    internal const string RestoreSchemaFortySevenSql = SchemaVersionFortyNinePostgreSqlTests.RestoreSchemaFortyEightSql + """
        DO $restore47$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='channel_inbound_events'::regclass
                    AND attname='voice_others_speaking' AND NOT attisdropped) THEN
                ALTER TABLE channel_inbound_events DROP COLUMN voice_others_speaking;
                UPDATE harness_schema_version SET version=47;
            END IF;
        END $restore47$;
        """;

    [PostgreSqlFact]
    public async Task VoiceOverlapIsNullableOnFreshAndUpgradedSchemas()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            fresh.ConnectionString, $"schema48-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema48-upgrade-{Guid.NewGuid():N}", "Upgrade");
        await TestDatabase.InitializeAsync(configuration, token);

        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaFortySevenSql);
        await ExecuteAsync(cs, RestoreSchemaFortySevenSql);
        Assert.Equal(47, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_attribute WHERE attrelid='channel_inbound_events'::regclass
                AND attname='voice_others_speaking' AND NOT attisdropped
            """));

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_attribute WHERE attrelid='channel_inbound_events'::regclass
                AND attname='voice_others_speaking' AND NOT attisdropped AND atttypid='boolean'::regtype
                AND NOT attnotnull AND NOT atthasdef
            """));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
