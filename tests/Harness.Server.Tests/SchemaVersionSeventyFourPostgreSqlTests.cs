using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores the schema-73 catalog from schema 76: what came after (75 and 76), and schema 74, which only raised the largest provider timeout. A longer one becomes the old largest.
public static class ProviderTimeoutSchemaRollback
{
    internal const string Sql = ProviderPurposesSchemaRollback.Sql + """
        DO $restore73$
        DECLARE bound record;
        BEGIN
            IF (SELECT version FROM harness_schema_version) <> 74 THEN RETURN; END IF;
            UPDATE providers SET request_timeout_seconds=900 WHERE request_timeout_seconds>900;
            UPDATE runs SET provider_request_timeout_seconds=900 WHERE provider_request_timeout_seconds>900;
            UPDATE conversation_compactions SET provider_request_timeout_seconds=900 WHERE provider_request_timeout_seconds>900;
            FOR bound IN
                SELECT conrelid::regclass AS place, conname, pg_get_constraintdef(oid) AS definition FROM pg_constraint
                WHERE (conrelid, conname) IN (('providers'::regclass, 'providers_request_timeout_seconds_check'),
                    ('runs'::regclass, 'runs_provider_snapshot_check'),
                    ('conversation_compactions'::regclass, 'conversation_compactions_provider_snapshot_check'))
            LOOP
                EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I, ADD CONSTRAINT %I %s',
                    bound.place, bound.conname, bound.conname, replace(bound.definition, '86400', '900'));
            END LOOP;
            UPDATE harness_schema_version SET version=73;
        END $restore73$;

        """;
}

/// <summary>Schema 74: a provider, and what runs and compactions keep of it, may have a timeout of up to a day.</summary>
public sealed class SchemaVersionSeventyFourPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeKeepsEveryTimeoutAndAcceptsALongerOne()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema74-{Guid.NewGuid():N}", "Provider timeout");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, ProviderTimeoutSchemaRollback.Sql);
        Assert.Equal(73, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));

        var (provider, conversation, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO providers (id, name, type, base_url, model, request_timeout_seconds, enabled, display_order)
                VALUES (@provider, 'Slow', 'vllm', 'https://slow.invalid/', 'm', 900, TRUE, 10);
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@conversation, @owner, 'Nova', '');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @conversation, 'Garden');
            INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
            """, ("provider", provider), ("owner", owner), ("conversation", conversation), ("run", run));
        var kept = await TimeoutsAsync();
        await Assert.ThrowsAsync<PostgresException>(() => LengthenAsync(901));

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            Assert.Equal(kept, await TimeoutsAsync());
        }
        await LengthenAsync(86_400);
        Assert.Equal("86400 86400", await TimeoutsAsync());
        await Assert.ThrowsAsync<PostgresException>(() => LengthenAsync(86_401));

        // The provider and what the run keeps of it.
        Task<string> TimeoutsAsync() => ScalarAsync<string>(cs, """
            SELECT concat((SELECT request_timeout_seconds FROM providers WHERE id=@provider), ' ',
                (SELECT provider_request_timeout_seconds FROM runs WHERE id=@run))
            """, ("provider", provider), ("run", run));
        Task LengthenAsync(int seconds) => ExecuteAsync(cs, """
            UPDATE providers SET request_timeout_seconds=@seconds WHERE id=@provider;
            UPDATE runs SET provider_request_timeout_seconds=@seconds WHERE id=@run;
            """, ("seconds", seconds), ("provider", provider), ("run", run));
    }
}
