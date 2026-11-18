using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 43 (MemoryWikiProvenance.SchemaSql, docs/memory.md "Block provenance"): a Wiki page can hold the provenance of its blocks. Existing pages keep none and are resolved from their
/// history and sources when read. RestoreSchemaFortyTwoSql is the release's down-SQL: it drops the column (the recorded
/// provenance is lost) and stamps version 42. It acts only while the column exists, so it composes with the earlier steps'
/// down-SQL. Run the schema-42 image's migration job afterwards.
/// </summary>
public sealed class SchemaVersionFortyThreePostgreSqlTests
{
    internal const string RestoreSchemaFortyTwoSql = """
        DO $restore42$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid=to_regclass(format('%I.agent_memory_wiki_pages', current_schema()))
                    AND attname='block_provenance' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 42;
                ALTER TABLE agent_memory_wiki_pages DROP COLUMN block_provenance;
            END IF;
        END $restore42$;
        """;

    [PostgreSqlFact]
    public async Task PagesGainBlockProvenanceAndTheDownSqlRestoresSchemaFortyOneOne()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema42-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema42-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // Down, twice (idempotent): version 42, no column, page writes go on, and this build refuses it.
        var (agent, page) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO agent_memory_wiki_pages(id,owner_user_id,agent_id,path,title,markdown,block_provenance)
                VALUES(@page,@owner,@agent,'pets','Pets','Neo is a beagle.','{"md":"x","b":[]}');
            """, ("owner", owner), ("agent", agent), ("page", page));
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + RestoreSchemaFortyTwoSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + RestoreSchemaFortyTwoSql);
        Assert.Equal(42, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.False(await ScalarAsync<bool>(cs, """
            SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='agent_memory_wiki_pages'::regclass AND attname='block_provenance' AND NOT attisdropped)
            """));
        await ExecuteAsync(cs, "UPDATE agent_memory_wiki_pages SET markdown='Neo is a beagle born in 2019.' WHERE id=@page;", ("page", page));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 42 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again: the page has no provenance yet (resolved when read), a non-object is refused, and the catalog is a fresh one's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.True(await ScalarAsync<bool>(cs, "SELECT block_provenance IS NULL FROM agent_memory_wiki_pages WHERE id=@page", ("page", page)));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE agent_memory_wiki_pages SET block_provenance='[]' WHERE id=@page;", ("page", page)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
