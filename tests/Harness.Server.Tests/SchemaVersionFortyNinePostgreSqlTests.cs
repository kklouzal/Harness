using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 49 adds Sidechat outcomes and identifies Sidechat-driven admissions in existing diagnostics.</summary>
public sealed class SchemaVersionFortyNinePostgreSqlTests
{
    internal const string RestoreSchemaFortyEightSql = SchemaVersionFiftyPostgreSqlTests.RestoreSchemaFortyNineSql + """
        DO $restore48$ BEGIN
            IF to_regclass(format('%I.channel_voice_sidechat_scores', current_schema())) IS NOT NULL THEN
                DROP TRIGGER channel_inbound_events_retire_voice_sidechat_score ON channel_inbound_events;
                DROP FUNCTION harness_retire_voice_sidechat_score();
                DROP TABLE channel_voice_sidechat_scores;
                UPDATE channel_inbound_events SET disposition_detail=NULL WHERE disposition_detail='sidechat';
                UPDATE channel_addressee_scores SET live_reason=CASE WHEN live_decision='respond' THEN 'always' ELSE 'none' END
                    WHERE live_reason='sidechat';
                ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_disposition_detail_check;
                ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
                    CHECK (disposition_detail IS NULL OR disposition_detail IN ('name_mentioned', 'audience'));
                ALTER TABLE channel_addressee_scores DROP CONSTRAINT channel_addressee_scores_live_reason_check;
                ALTER TABLE channel_addressee_scores ADD CONSTRAINT channel_addressee_scores_live_reason_check
                    CHECK (live_reason IN ('call', 'mention', 'native', 'always', 'audience', 'none'));
                UPDATE harness_schema_version SET version=48;
            END IF;
        END $restore48$;
        """;

    [PostgreSqlFact]
    public async Task SidechatMigrationMatchesFreshSchemaAndRestoresThePriorCatalog()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            fresh.ConnectionString, $"schema49-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema49-upgrade-{Guid.NewGuid():N}", "Upgrade");
        await TestDatabase.InitializeAsync(configuration, token);

        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaFortyEightSql);
        await ExecuteAsync(cs, RestoreSchemaFortyEightSql);
        Assert.Equal(48, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT to_regclass('channel_voice_sidechat_scores') IS NULL"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_constraint
            WHERE connamespace=current_schema()::regnamespace AND
                conname IN ('channel_inbound_events_disposition_detail_check', 'channel_addressee_scores_live_reason_check')
                AND pg_get_constraintdef(oid) LIKE '%''sidechat''%'
            """));

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
