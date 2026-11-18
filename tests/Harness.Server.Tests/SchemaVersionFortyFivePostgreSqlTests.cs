using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 45 (DreamSelfTuning.SchemaSql, docs/memory.md "Dreaming"): every Dream chunk attempt is recorded for the
/// self-tuning start budget. RestoreSchemaFortyFourSql is the release's down-SQL: it drops the attempts (the schema-44 build
/// starts every fresh chunk at the provider limit) and stamps version 44. It acts only while the table exists, so it
/// composes with the earlier steps' down-SQL. Run the schema-44 image's migration job afterwards.
/// </summary>
public sealed class SchemaVersionFortyFivePostgreSqlTests
{
    internal const string RestoreSchemaFortyFourSql = """
        DO $restore44$ BEGIN
            IF to_regclass(format('%I.memory_dream_attempts', current_schema())) IS NOT NULL THEN
                UPDATE harness_schema_version SET version = 44;
                DROP TABLE memory_dream_attempts;
            END IF;
        END $restore44$;
        """;

    [PostgreSqlFact]
    public async Task DreamAttemptsAreRecordedAndTheDownSqlRestoresSchemaFortyFour()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema45-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema45-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        var ids = new (string, object)[]
        {
            ("owner", owner), ("agent", Guid.NewGuid()), ("conversation", Guid.NewGuid()), ("page", Guid.NewGuid()),
            ("run", Guid.NewGuid()), ("provider", Guid.NewGuid())
        };
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Dreamed');
            INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id) VALUES (@page,@owner,@agent,@conversation);
            INSERT INTO memory_maintenance_runs(id,owner_user_id,agent_id,kind,cutoff_at,conversation_id)
                VALUES (@run,@owner,@agent,'dream',clock_timestamp(),@conversation);
            """, ids);
        const string insertSql = """
            INSERT INTO memory_dream_attempts(owner_user_id,agent_id,maintenance_run_id,page_id,stage,item_cursor,end_item,
                provider_id,model,limit_source,source_tokens,prompt_tokens,outcome,rejection,generations)
            VALUES (@owner,@agent,@run,@page,1,0,{0},@provider,'m','provider',100,120,'{1}',{2},2);
            """;
        await ExecuteAsync(cs, string.Format(insertSql, 3, "accepted", "NULL"), ids);

        // Down, twice (idempotent): version 44, the attempts gone, and this build refuses it.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + RestoreSchemaFortyFourSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + RestoreSchemaFortyFourSql);
        Assert.Equal(44, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT to_regclass('memory_dream_attempts') IS NOT NULL"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 44 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up, twice: the table is a fresh one's; an accepted attempt names no rejection, a rejected one does, and a range
        // never ends before its cursor. Attempts go with their page.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        await ExecuteAsync(cs, string.Format(insertSql, 1, "narrowed", "'invalid_decision'"), ids);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, string.Format(insertSql, 1, "accepted", "'output_limit'"), ids));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, string.Format(insertSql, 1, "narrowed", "NULL"), ids));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            string.Format(insertSql, 1, "narrowed", "'invalid_decision'").Replace("1,0,1,", "1,2,1,", StringComparison.Ordinal), ids));
        await ExecuteAsync(cs, "DELETE FROM memory_dream_pages WHERE id=@page;", ids);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_dream_attempts"));
    }
}
