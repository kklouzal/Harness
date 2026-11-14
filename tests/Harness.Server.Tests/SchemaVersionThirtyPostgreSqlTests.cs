using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 30 added Dreaming's fourth stage, the skill review, after three memory reviews; schema 31 keeps one memory
/// review and the skill review (DreamStagesSchema.SchemaSql converts a schema-29 database in the same step).
/// RestoreSchemaTwentyNineSql is schema 30's down-SQL, after schema 31's: a page in stage 4 has finished its memory review
/// and is closed as a stage-3 page (losing only its pending skill review and stage-4 receipts); windows Dreaming marked keep
/// their flag, which the schema-29 image never promotes. Run the schema-29 image's migration job afterwards.
/// </summary>
public sealed class SchemaVersionThirtyPostgreSqlTests
{
    internal const string RestoreSchemaTwentyNineSql = SchemaVersionThirtyOnePostgreSqlTests.RestoreSchemaThirtySql + """
        UPDATE harness_schema_version SET version = 29;
        DELETE FROM memory_dream_receipts WHERE stage=4;
        DROP INDEX IF EXISTS memory_dream_pages_open_idx, memory_dream_pages_conversation_open_idx;
        ALTER TABLE memory_dream_pages DROP CONSTRAINT IF EXISTS memory_dream_pages_stage_four_state_check,
            DROP CONSTRAINT IF EXISTS memory_dream_pages_current_stage_check,
            DROP CONSTRAINT IF EXISTS memory_dream_pages_stage_state_check,
            DROP CONSTRAINT IF EXISTS memory_dream_pages_stage_retry_check;
        UPDATE memory_dream_pages SET current_stage=3, stage_item_cursor=0, stage_character_offset=0, stage_chunk_limit=NULL,
            stage_retry_stage=NULL, stage_retry_until_item=NULL WHERE current_stage=4;
        UPDATE memory_dream_pages SET stage_retry_stage=NULL, stage_retry_until_item=NULL WHERE stage_retry_stage=4;
        ALTER TABLE memory_dream_pages DROP COLUMN IF EXISTS stage_four_completed_at, DROP COLUMN IF EXISTS completed_at,
            ADD CONSTRAINT memory_dream_pages_current_stage_check CHECK (current_stage BETWEEN 1 AND 3),
            ADD CONSTRAINT memory_dream_pages_stage_state_check CHECK (
                (current_stage=1 AND stage_one_completed_at IS NULL
                    AND stage_two_completed_at IS NULL AND stage_three_completed_at IS NULL)
                OR (current_stage=2 AND stage_one_completed_at IS NOT NULL
                    AND stage_two_completed_at IS NULL AND stage_three_completed_at IS NULL)
                OR (current_stage=3 AND stage_one_completed_at IS NOT NULL
                    AND stage_two_completed_at IS NOT NULL)),
            ADD CONSTRAINT memory_dream_pages_stage_retry_check
                CHECK ((stage_retry_stage IS NULL) = (stage_retry_until_item IS NULL)
                    AND (stage_retry_stage IS NULL
                        OR (stage_retry_stage BETWEEN 1 AND 3 AND stage_retry_until_item > 0)));
        ALTER TABLE memory_dream_receipts DROP CONSTRAINT memory_dream_receipts_stage_check,
            ADD CONSTRAINT memory_dream_receipts_stage_check CHECK (stage BETWEEN 1 AND 3);
        CREATE INDEX IF NOT EXISTS memory_dream_pages_due_idx
            ON memory_dream_pages (available_at, created_at, id)
            WHERE stage_three_completed_at IS NULL;
        CREATE INDEX IF NOT EXISTS memory_dream_pages_conversation_due_idx
            ON memory_dream_pages (owner_user_id, conversation_id, available_at, created_at, id)
            WHERE stage_three_completed_at IS NULL;
        """;

    [PostgreSqlFact]
    public async Task SchemaTwentyNinePagesConvertStraightToTheTwoStages()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema30-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema30-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        await ExecuteAsync(cs, RestoreSchemaTwentyNineSql);
        Assert.Equal(29, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        // Pages in each schema-29 state: stage 1 open (with a retry range), stage 2 and 3 open, stage 3 finished.
        var (agent, conversation, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (first, second, third, finished, message) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var finishedAt = new DateTime(2026, 11, 10, 6, 0, 0, DateTimeKind.Utc);
        (string, object)[] ids = [("owner", owner), ("agent", agent), ("conversation", conversation), ("run", run), ("first", first),
            ("second", second), ("third", third), ("finished", finished), ("message", message), ("finished_at", finishedAt)];
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Dreamed');
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','A fact.');
            INSERT INTO memory_maintenance_runs(id,owner_user_id,agent_id,conversation_id,kind,status,cutoff_at,completed_at)
                VALUES(@run,@owner,@agent,@conversation,'dream','succeeded',@finished_at,@finished_at);
            INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id,current_stage,
                stage_one_completed_at,stage_two_completed_at,stage_three_completed_at,stage_retry_stage,stage_retry_until_item) VALUES
                (@first,@owner,@agent,@conversation,1,NULL,NULL,NULL,1,2),
                (@second,@owner,@agent,@conversation,2,@finished_at,NULL,NULL,NULL,NULL),
                (@third,@owner,@agent,@conversation,3,@finished_at,@finished_at,NULL,NULL,NULL),
                (@finished,@owner,@agent,@conversation,3,@finished_at,@finished_at,@finished_at,NULL,NULL);
            INSERT INTO memory_dream_page_messages(page_id,ordinal,source_message_id) VALUES(@finished,0,@message);
            INSERT INTO memory_dream_receipts(source_message_id,owner_user_id,agent_id,maintenance_run_id,outcome,content_hash,stage,page_id)
                SELECT @message,@owner,@agent,@run,'processed',sha256(convert_to('A fact.','UTF8')),stage,@finished FROM generate_series(1,3) stage;
            """, ids);

        // Up, twice: the stage-1 page stays open with its retry range; the others finished their memory review.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, SchemaVersionThirtyOnePostgreSqlTests.StageObjectsSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        Assert.Equal(1L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM memory_dream_pages WHERE id=@first AND current_stage=1 AND completed_at IS NULL AND stage_retry_stage=1 AND stage_retry_until_item=2", ids));
        Assert.Equal(finishedAt, await ScalarAsync<DateTime>(cs,
            "SELECT completed_at FROM memory_dream_pages WHERE id=@finished AND current_stage=1 AND stage_one_completed_at=@finished_at", ids));
        Assert.Equal(2L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM memory_dream_pages WHERE id IN (@second,@third) AND current_stage=1 AND stage_one_completed_at=@finished_at AND completed_at IS NOT NULL", ids));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_dream_receipts WHERE source_message_id=@message AND stage=1", ids));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_dream_receipts WHERE source_message_id=@message", ids));
    }
}
