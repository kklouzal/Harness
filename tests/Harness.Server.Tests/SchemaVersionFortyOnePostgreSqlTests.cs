using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 41 (MemoryWikiHistory.SchemaSql, docs/memory.md "Page history"; AccountCloakIdentity.SchemaSql, docs/accounts.md
/// "Cloak user id"): every Wiki page write keeps the version it replaced, and an account can hold its Cloak user id.
/// RestoreSchemaFortySql is the release's down-SQL: it drops the history (its versions are lost), its triggers and the
/// accounts' Cloak user ids, and stamps version 40. It acts only while the history table exists, so it composes with the
/// earlier steps' down-SQL. Run the schema-40 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionFortyOnePostgreSqlTests
{
    internal const string RestoreSchemaFortySql = """
        DO $restore40$ BEGIN
            IF to_regclass(format('%I.agent_memory_wiki_page_history', current_schema())) IS NOT NULL THEN
                UPDATE harness_schema_version SET version = 40;
                DROP TRIGGER IF EXISTS agent_memory_wiki_pages_history_write ON agent_memory_wiki_pages;
                DROP TRIGGER IF EXISTS agent_memory_wiki_pages_history_update ON agent_memory_wiki_pages;
                DROP FUNCTION IF EXISTS harness_record_wiki_page_history();
                DROP TABLE agent_memory_wiki_page_history;
                ALTER TABLE users DROP COLUMN IF EXISTS cloak_user_id;
            END IF;
        END $restore40$;
        """;

    [PostgreSqlFact]
    public async Task PageWritesKeepTheirHistoryAndTheDownSqlRestoresSchemaThirtyNine()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema40-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema40-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        var (agent, page) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO agent_memory_wiki_pages(id,owner_user_id,agent_id,path,title,markdown) VALUES(@page,@owner,@agent,'pets','Pets','Neo is a beagle.');
            UPDATE agent_memory_wiki_pages SET markdown='Neo is a beagle born in 2019.' WHERE id=@page;
            UPDATE users SET cloak_user_id='0f8fad5bd9cb469fa16570867728950e' WHERE id=@owner;
            """, ("owner", owner), ("agent", agent), ("page", page));
        Assert.Equal("created,updated", await ScalarAsync<string>(cs,
            "SELECT string_agg(change, ',' ORDER BY changed_at) FROM agent_memory_wiki_page_history WHERE page_id=@page", ("page", page)));

        // Down, twice (idempotent): version 40, no history, no Cloak user id, page writes go on, and this build refuses it.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + RestoreSchemaFortySql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + RestoreSchemaFortySql);
        Assert.Equal(40, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT to_regclass('agent_memory_wiki_page_history') IS NOT NULL"));
        Assert.False(await ScalarAsync<bool>(cs, """
            SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='users'::regclass AND attname='cloak_user_id' AND NOT attisdropped)
            """));
        await ExecuteAsync(cs, "UPDATE agent_memory_wiki_pages SET markdown='Neo is a beagle.' WHERE id=@page; DELETE FROM agent_memory_wiki_pages WHERE id=@page;",
            ("page", page));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 40 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: an empty history that records the next write, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM agent_memory_wiki_page_history"));
        await ExecuteAsync(cs, "INSERT INTO agent_memory_wiki_pages(id,owner_user_id,agent_id,path,title,markdown) VALUES(@page,@owner,@agent,'pets','Pets','Neo.')",
            ("owner", owner), ("agent", agent), ("page", page));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM agent_memory_wiki_page_history"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
