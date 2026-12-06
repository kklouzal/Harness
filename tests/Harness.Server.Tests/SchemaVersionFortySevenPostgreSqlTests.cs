using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 47 (SubagentSchema.WaitMembersSql, docs/execution.md "Subagents"): a team wait may name the members it waits for
/// (team_waits.members). RestoreSchemaFortySixSql is the release's down-SQL: it drops the column and stamps version 46; a
/// pending wait that named members then waits for every child (its mode kept), as a schema-46 wait does. It acts only while
/// the column exists, so it composes with the earlier steps' down-SQL; stored functions that embed the report hold get their
/// schema-46 text back. Run the schema-46 image's migration job afterwards.
/// </summary>
public sealed class SchemaVersionFortySevenPostgreSqlTests
{
    internal const string RestoreSchemaFortySixSql = EsphomeVoiceSchemaRollback.RestoreSchemaFortyNineSql
        + EsphomeVoiceSchemaRollback.RestoreSchemaFortyEightSql
        + EsphomeVoiceSchemaRollback.RestoreSchemaFortySevenSql + """
        DO $restore46$ DECLARE f record; BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute
                    WHERE attrelid=to_regclass(format('%I.team_waits', current_schema())) AND attname='members' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 46;
                -- Stored functions embed the report hold (ConversationWakeStore.AutonomousWakeSql, through the one-shot
                -- retirement rule); their schema-47 form names the column dropped below, so they are put back to the
                -- schema-46 form, which an older step's down-SQL may re-create.
                FOR f IN SELECT p.oid FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace
                    AND p.prosrc LIKE '%held_wait.members%' LOOP
                    EXECUTE replace(replace(replace(pg_get_functiondef(f.oid), E'\r\n', E'\n'),
                        E'held_wait.conversation_id=wake.conversation_id\n       AND (held_wait.mode=''all'' OR (held_wait.members IS NOT NULL AND NOT EXISTS (SELECT 1 FROM subagent_tasks held_source\n           WHERE held_source.id=wake.source_id AND held_source.member_id=ANY(held_wait.members))))',
                        E'held_wait.conversation_id=wake.conversation_id AND held_wait.mode=''all'''),
                        E'\n             AND (held_wait.members IS NULL OR held_child.id=ANY(held_wait.members))', '');
                END LOOP;
                ALTER TABLE team_waits DROP COLUMN members;
            END IF;
        END $restore46$;
        """;

    [PostgreSqlFact]
    public async Task WaitsNameMembersAndTheDownSqlRestoresSchemaFortySix()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema47-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema47-upgrade-{Guid.NewGuid():N}", "Upgrade");
        await TestDatabase.InitializeAsync(configuration, token);
        var cs = upgraded.ConnectionString;
        const string ColumnSql = """
            SELECT count(*) FROM pg_attribute WHERE attrelid='team_waits'::regclass AND attname='members' AND NOT attisdropped
            """;
        const string DroppedSql = "SELECT count(*) FROM pg_attribute WHERE attrelid='team_waits'::regclass AND attisdropped";
        Assert.Equal(1L, await ScalarAsync<long>(cs, ColumnSql));

        // Down, twice (idempotent): version 46, no column; this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaFortySixSql);
        await ExecuteAsync(cs, RestoreSchemaFortySixSql);
        Assert.Equal(46, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, ColumnSql));
        Assert.Equal(0L, await ScalarAsync<long>(cs, """
            SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace AND prosrc LIKE '%held_wait.members%'
            """));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 46 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up, twice: the column is back, the second migration changes nothing, and the catalog is a fresh schema's apart from
        // the dropped column's slot.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        var dropped = await ScalarAsync<long>(cs, DroppedSql);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(dropped, await ScalarAsync<long>(cs, DroppedSql));
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, ColumnSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
