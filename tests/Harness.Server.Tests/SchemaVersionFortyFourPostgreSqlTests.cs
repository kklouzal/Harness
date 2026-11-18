using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 44 (DreamSizing.SchemaSql, docs/memory.md "Dreaming"): a Dream page's narrowed budget is a source-token count
/// (stage_chunk_tokens) instead of a message count (stage_chunk_limit). A page narrowed under the old rule keeps its
/// rejected range and loses only the count. RestoreSchemaFortyThreeSql is the release's down-SQL: it restores the count
/// column (empty: a narrowed page reads its next chunk at full size), drops the token budget and stamps version 43. It
/// acts only while the token column exists, so it composes with the earlier steps' down-SQL. Run the schema-43 image's
/// migration job afterwards.
/// </summary>
public sealed class SchemaVersionFortyFourPostgreSqlTests
{
    internal const string RestoreSchemaFortyThreeSql = """
        DO $restore43$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid=to_regclass(format('%I.memory_dream_pages', current_schema()))
                    AND attname='stage_chunk_tokens' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 43;
                ALTER TABLE memory_dream_pages DROP COLUMN stage_chunk_tokens,
                    ADD COLUMN stage_chunk_limit integer,
                    ADD CONSTRAINT memory_dream_pages_stage_chunk_limit_check
                        CHECK (stage_chunk_limit IS NULL OR stage_chunk_limit > 0);
            END IF;
        END $restore43$;
        """;

    [PostgreSqlFact]
    public async Task NarrowedPagesKeepTheirRangeAcrossTheTokenBudgetAndTheDownSqlRestoresSchemaFortyThree()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema44-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema44-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // Down, twice (idempotent): version 43, the count column back, and this build refuses it.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + RestoreSchemaFortyThreeSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + RestoreSchemaFortyThreeSql);
        Assert.Equal(43, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 43 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // A page narrowed by the schema-43 rule (to 2 messages, range ending at message 4).
        var ids = new (string, object)[]
        {
            ("owner", owner), ("agent", Guid.NewGuid()), ("conversation", Guid.NewGuid()), ("page", Guid.NewGuid()),
            ("m0", Guid.NewGuid()), ("m1", Guid.NewGuid())
        };
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Dreamed');
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                SELECT id,@owner,@conversation,'user','A fact.' FROM unnest(ARRAY[@m0,@m1]) id;
            INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id,current_stage,stage_item_cursor,
                stage_retry_stage,stage_retry_until_item,stage_chunk_limit) VALUES (@page,@owner,@agent,@conversation,1,0,1,2,1);
            INSERT INTO memory_dream_page_messages(page_id,ordinal,source_message_id) VALUES(@page,0,@m0),(@page,1,@m1);
            """, ids);

        // Up, twice: the range stays, the count goes, a budget must be positive, and the catalog is a fresh one's. A
        // repeated migration neither re-adds nor re-drops the count column (each dropped column keeps an attribute slot,
        // and a table has at most 1,600).
        const string droppedColumnsSql = """
            SELECT count(*)::int FROM pg_attribute
            WHERE attrelid=to_regclass(format('%I.memory_dream_pages', current_schema())) AND attisdropped
            """;
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        var dropped = await ScalarAsync<int>(cs, droppedColumnsSql);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(dropped, await ScalarAsync<int>(cs, droppedColumnsSql));
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("1|2|", await ScalarAsync<string>(cs, """
            SELECT concat_ws('|', stage_retry_stage, stage_retry_until_item, COALESCE(stage_chunk_tokens::text, ''))
            FROM memory_dream_pages WHERE id=@page
            """, ids));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE memory_dream_pages SET stage_chunk_tokens=0 WHERE id=@page;", ids));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
