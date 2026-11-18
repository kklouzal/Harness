using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 31 (DreamStagesSchema.SchemaSql, docs/memory.md "Dreaming"): Dreaming takes two stages, one memory review (1)
/// and the skill review (2). memory_dream_pages loses stage_three_completed_at and stage_four_completed_at; current_stage,
/// stage_retry_stage and memory_dream_receipts.stage allow 1 to 2; memory_write_candidates loses dream_stage (its check
/// and its index go with it; a plain check keeps an explicit request off Dream pages). Every page, receipt of stage 1 and
/// candidate stays. RestoreSchemaThirtySql is the release's down-SQL: a page that finished its memory review returns as a
/// finished stage-3 page (or a stage-4 page, as its skill review stands); it loses no candidate. Run the schema-30 image's
/// migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionThirtyOnePostgreSqlTests
{
    // Schema 38's, 37's, 36's, 35's, 34's, 33's then 32's down-SQL run first, so this is the whole way down from the current schema.
    internal const string RestoreSchemaThirtySql = SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + SchemaVersionThirtySixPostgreSqlTests.RestoreSchemaThirtyFiveSql + SchemaVersionThirtyFivePostgreSqlTests.RestoreSchemaThirtyFourSql
        + SchemaVersionThirtyFourPostgreSqlTests.RestoreSchemaThirtyThreeSql
        + SchemaVersionThirtyThreePostgreSqlTests.RestoreSchemaThirtyTwoSql
        + SchemaVersionThirtyTwoPostgreSqlTests.RestoreSchemaThirtyOneSql + """
        -- Idempotent: it runs only on a schema-31 shape (no stage_three_completed_at).
        DO $restore31$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='memory_dream_pages'::regclass
                    AND attname='stage_three_completed_at' AND NOT attisdropped) THEN
                UPDATE harness_schema_version SET version = 30;
                ALTER TABLE memory_dream_pages DROP CONSTRAINT IF EXISTS memory_dream_pages_current_stage_check,
                    DROP CONSTRAINT IF EXISTS memory_dream_pages_stage_state_check,
                    DROP CONSTRAINT IF EXISTS memory_dream_pages_stage_retry_check,
                    ADD COLUMN stage_three_completed_at timestamp with time zone,
                    ADD COLUMN stage_four_completed_at timestamp with time zone;
                UPDATE memory_dream_pages SET
                    stage_four_completed_at=CASE WHEN current_stage=2 THEN stage_two_completed_at END,
                    stage_three_completed_at=stage_one_completed_at,
                    stage_two_completed_at=stage_one_completed_at,
                    stage_retry_stage=CASE WHEN stage_retry_stage=2 THEN 4 ELSE stage_retry_stage END,
                    current_stage=CASE WHEN current_stage=2 THEN 4 WHEN stage_one_completed_at IS NOT NULL THEN 3 ELSE 1 END;
                ALTER TABLE memory_dream_pages
                    ADD CONSTRAINT memory_dream_pages_current_stage_check CHECK (current_stage BETWEEN 1 AND 4),
                    ADD CONSTRAINT memory_dream_pages_check2 CHECK (stage_three_completed_at IS NULL OR stage_two_completed_at IS NOT NULL),
                    ADD CONSTRAINT memory_dream_pages_stage_state_check CHECK (
                        (current_stage=1 AND stage_one_completed_at IS NULL
                            AND stage_two_completed_at IS NULL AND stage_three_completed_at IS NULL)
                        OR (current_stage=2 AND stage_one_completed_at IS NOT NULL
                            AND stage_two_completed_at IS NULL AND stage_three_completed_at IS NULL)
                        OR (current_stage=3 AND stage_one_completed_at IS NOT NULL
                            AND stage_two_completed_at IS NOT NULL)
                        OR (current_stage=4 AND stage_three_completed_at IS NOT NULL)),
                    ADD CONSTRAINT memory_dream_pages_stage_four_state_check CHECK (
                        (stage_four_completed_at IS NULL OR (current_stage=4 AND completed_at IS NOT NULL))
                        AND (completed_at IS NULL OR stage_three_completed_at IS NOT NULL)
                        AND (current_stage<>4 OR completed_at IS NULL OR stage_four_completed_at IS NOT NULL)
                        AND (current_stage<>3 OR stage_three_completed_at IS NULL OR completed_at IS NOT NULL)),
                    ADD CONSTRAINT memory_dream_pages_stage_retry_check
                        CHECK ((stage_retry_stage IS NULL) = (stage_retry_until_item IS NULL)
                            AND (stage_retry_stage IS NULL
                                OR (stage_retry_stage BETWEEN 1 AND 4 AND stage_retry_until_item > 0)));
                ALTER TABLE memory_dream_receipts DROP CONSTRAINT memory_dream_receipts_stage_check;
                UPDATE memory_dream_receipts SET stage=4 WHERE stage=2;
                ALTER TABLE memory_dream_receipts ADD CONSTRAINT memory_dream_receipts_stage_check CHECK (stage BETWEEN 1 AND 4);
                -- Schema 30 reads a finished memory review from stage-3 receipts (vector retirement, the status backlog):
                -- the members of a page whose memory review finished get stage-2 and stage-3 copies of their stage-1 receipt.
                INSERT INTO memory_dream_receipts(source_message_id,owner_user_id,agent_id,maintenance_run_id,outcome,
                    content_hash,projection_version,created_at,stage,page_id)
                SELECT receipt.source_message_id,receipt.owner_user_id,receipt.agent_id,receipt.maintenance_run_id,
                    receipt.outcome,receipt.content_hash,receipt.projection_version,receipt.created_at,later.stage,receipt.page_id
                FROM memory_dream_receipts receipt
                JOIN memory_dream_pages page ON page.id=receipt.page_id AND page.stage_three_completed_at IS NOT NULL
                CROSS JOIN (VALUES (2),(3)) later(stage)
                WHERE receipt.stage=1
                ON CONFLICT DO NOTHING;
                DROP INDEX IF EXISTS memory_write_candidates_dream_page_idx;
                ALTER TABLE memory_write_candidates DROP CONSTRAINT IF EXISTS memory_write_candidates_dream_page_origin_check,
                    ADD COLUMN IF NOT EXISTS dream_stage smallint;
                UPDATE memory_write_candidates SET dream_stage=1 WHERE dream_page_id IS NOT NULL;
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_dream_stage_check CHECK (
                    (origin='explicit' AND dream_stage IS NULL AND dream_page_id IS NULL)
                    OR (origin='dream' AND (dream_stage IS NULL OR dream_stage BETWEEN 1 AND 3)));
                CREATE INDEX memory_write_candidates_dream_page_idx
                    ON memory_write_candidates (dream_page_id, dream_stage, updated_at)
                    WHERE origin='dream' AND dream_page_id IS NOT NULL;
            END IF;
        END $restore31$;
        """;

    // The schema-30 shape's objects that schema 31 removes.
    internal const string StageObjectsSql = """
        SELECT (SELECT count(*) FROM pg_attribute WHERE attrelid='memory_dream_pages'::regclass
                    AND attname IN ('stage_three_completed_at','stage_four_completed_at') AND NOT attisdropped)
             + (SELECT count(*) FROM pg_attribute WHERE attrelid='memory_write_candidates'::regclass
                    AND attname='dream_stage' AND NOT attisdropped)
             + (SELECT count(*) FROM pg_constraint WHERE conrelid='memory_dream_pages'::regclass
                    AND conname='memory_dream_pages_stage_four_state_check')
        """;

    // Each receipt stage with the ordinals of its messages (m0 is 1).
    private const string ReceiptStagesSql = """
        SELECT string_agg(stage || ':' || members, ';' ORDER BY stage) FROM (
            SELECT stage, string_agg(ord::text, ',' ORDER BY ord) AS members
            FROM memory_dream_receipts JOIN unnest(ARRAY[@m0,@m1,@m2,@m3,@m4,@m5]) WITH ORDINALITY AS m(source_message_id, ord)
                USING (source_message_id)
            GROUP BY stage) receipts
        """;

    [PostgreSqlFact]
    public async Task SchemaThirtyPagesInEveryStageConvertInPlaceKeepingEveryCandidate()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema31-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema31-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        Assert.Equal(0L, await ScalarAsync<long>(cs, StageObjectsSql));

        await ExecuteAsync(cs, RestoreSchemaThirtySql);
        Assert.Equal(4L, await ScalarAsync<long>(cs, StageObjectsSql));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 30 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // One page in every schema-30 state, each with one message: stage 1 open (mid-way, with a retry range), stage 2 and
        // 3 open (mid-way through the focused reviews), stage 3 finished, stage 4 open (with a retry range) and stage 4
        // finished. Receipts as schema 30 wrote them; Dream candidates of each stage (curated, failed and pending), and an
        // explicit request.
        var (agent, conversation, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var pages = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var messages = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var at = new DateTime(2026, 11, 10, 6, 0, 0, DateTimeKind.Utc);
        (string, object)[] ids = [("owner", owner), ("agent", agent), ("conversation", conversation), ("run", run), ("at", at),
            .. pages.Select((page, index) => ($"p{index}", (object)page)), .. messages.Select((message, index) => ($"m{index}", (object)message))];
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Dreamed');
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                SELECT id,@owner,@conversation,'user','A fact.' FROM unnest(ARRAY[@m0,@m1,@m2,@m3,@m4,@m5]) id;
            INSERT INTO memory_maintenance_runs(id,owner_user_id,agent_id,conversation_id,kind,status,cutoff_at,completed_at)
                VALUES(@run,@owner,@agent,@conversation,'dream','succeeded',@at,@at);
            INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id,current_stage,stage_item_cursor,
                stage_one_completed_at,stage_two_completed_at,stage_three_completed_at,stage_four_completed_at,completed_at,
                stage_retry_stage,stage_retry_until_item,stage_chunk_limit) VALUES
                (@p0,@owner,@agent,@conversation,1,0,NULL,NULL,NULL,NULL,NULL,1,1,1),
                (@p1,@owner,@agent,@conversation,2,0,@at,NULL,NULL,NULL,NULL,2,1,1),
                (@p2,@owner,@agent,@conversation,3,0,@at,@at,NULL,NULL,NULL,NULL,NULL,NULL),
                (@p3,@owner,@agent,@conversation,3,0,@at,@at,@at + interval '1 hour',NULL,@at + interval '1 hour',NULL,NULL,NULL),
                (@p4,@owner,@agent,@conversation,4,0,@at,@at,@at + interval '1 hour',NULL,NULL,4,1,1),
                (@p5,@owner,@agent,@conversation,4,0,@at,@at,@at + interval '1 hour',@at + interval '2 hours',@at + interval '2 hours',NULL,NULL,NULL);
            INSERT INTO memory_dream_page_messages(page_id,ordinal,source_message_id)
                VALUES(@p0,0,@m0),(@p1,0,@m1),(@p2,0,@m2),(@p3,0,@m3),(@p4,0,@m4),(@p5,0,@m5);
            INSERT INTO memory_dream_receipts(source_message_id,owner_user_id,agent_id,maintenance_run_id,outcome,content_hash,stage,page_id)
                SELECT item.source_message_id,@owner,@agent,@run,'processed',sha256(convert_to('A fact.','UTF8')),stage,item.page_id
                FROM memory_dream_page_messages item JOIN memory_dream_pages page ON page.id=item.page_id
                CROSS JOIN generate_series(1,4) stage
                WHERE stage < page.current_stage OR (stage=page.current_stage AND page.completed_at IS NOT NULL);
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,origin,evidence_message_ids,
                status,dream_maintenance_run_id,dream_page_id,dream_stage)
                SELECT gen_random_uuid(),@owner,@agent,'remember',fact,sha256(convert_to(fact,'UTF8')),'dream',ARRAY[message],
                    status,@run,page,stage
                FROM (VALUES ('Curated in stage 2.',@m3,'curated',@p3,2),('Failed in stage 3.',@m3,'failed',@p3,3),
                    ('Pending from stage 2.',@m1,'pending',@p1,2),('Pending from stage 3.',@m2,'pending',@p2,3),
                    ('Pending from stage 1.',@m0,'pending',@p0,1)) v(fact,message,status,page,stage);
            INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,content,content_hash)
                VALUES(gen_random_uuid(),@owner,@agent,'An explicit request.',sha256(convert_to('An explicit request.','UTF8')));
            """, ids);

        // Up, twice.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, StageObjectsSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        // Every page and candidate stays; each page's state, in page order.
        Assert.Equal(
            "1|0|0|0|1|1|;1|1|0|1|||;1|1|0|1|||;1|1|0|1|||;2|1|0|0|2|1|;2|1|1|1|||",
            await ScalarAsync<string>(cs, """
                SELECT string_agg(concat_ws('|', current_stage, (stage_one_completed_at IS NOT NULL)::int,
                    (stage_two_completed_at IS NOT NULL)::int, (completed_at IS NOT NULL)::int, COALESCE(stage_retry_stage::text, ''), COALESCE(stage_retry_until_item::text, ''),
                    COALESCE(stage_chunk_tokens::text, '')), ';' ORDER BY ord)
                FROM memory_dream_pages JOIN unnest(ARRAY[@p0,@p1,@p2,@p3,@p4,@p5]) WITH ORDINALITY AS p(id, ord) USING (id)
                """, ids));
        // The finished memory review keeps its time: old stage 3's, or stage 1's for a page closed mid-way.
        Assert.Equal(at.AddHours(1), await ScalarAsync<DateTime>(cs, "SELECT stage_one_completed_at FROM memory_dream_pages WHERE id=@p3", ids));
        Assert.Equal(at, await ScalarAsync<DateTime>(cs, "SELECT stage_one_completed_at FROM memory_dream_pages WHERE id=@p1", ids));
        Assert.Equal(at.AddHours(2), await ScalarAsync<DateTime>(cs, "SELECT stage_two_completed_at FROM memory_dream_pages WHERE id=@p5", ids));
        // Receipts: every reviewed message keeps its stage-1 receipt; the finished skill review's is stage 2 now.
        Assert.Equal("1:2,3,4,5,6;2:6", await ScalarAsync<string>(cs, ReceiptStagesSql, ids));
        Assert.Equal(6L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_write_candidates WHERE owner_user_id=@owner", ids));
        Assert.Equal(3L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM memory_write_candidates WHERE owner_user_id=@owner AND origin='dream' AND status='pending' AND dream_page_id IS NOT NULL", ids));

        // Refused: a stage beyond 2, a finished memory review left open in stage 1, a closed stage-1 page without its
        // memory time, a skill time in stage 1, a stage-2 page before its memory review, a retry tag beyond 2, a receipt of
        // stage 3, and a Dream page on an explicit request.
        foreach (var refused in new[]
        {
            "UPDATE memory_dream_pages SET current_stage=3 WHERE id=@p3",
            "UPDATE memory_dream_pages SET completed_at=NULL WHERE id=@p3",
            "UPDATE memory_dream_pages SET completed_at=@at WHERE id=@p0",
            "UPDATE memory_dream_pages SET stage_two_completed_at=@at WHERE id=@p3",
            "UPDATE memory_dream_pages SET current_stage=2 WHERE id=@p0",
            "UPDATE memory_dream_pages SET stage_retry_stage=3 WHERE id=@p0",
            "UPDATE memory_dream_receipts SET stage=3 WHERE stage=2",
            "UPDATE memory_write_candidates SET dream_page_id=@p0 WHERE origin='explicit'",
        })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, refused, ids))).SqlState);

        // Down and up again: the down-SQL keeps every page and candidate, and the schema converges on a fresh one's.
        await ExecuteAsync(cs, RestoreSchemaThirtySql);
        Assert.Equal(4L, await ScalarAsync<long>(cs, StageObjectsSql));
        Assert.Equal("1,3,3,3,4,4", await ScalarAsync<string>(cs,
            "SELECT string_agg(current_stage::text, ',' ORDER BY ord) FROM memory_dream_pages JOIN unnest(ARRAY[@p0,@p1,@p2,@p3,@p4,@p5]) WITH ORDINALITY AS p(id, ord) USING (id)", ids));
        // Schema 30 sees every finished memory review as finished through stage 3; the skill review's receipt is stage 4.
        Assert.Equal("1:2,3,4,5,6;2:2,3,4,5,6;3:2,3,4,5,6;4:6", await ScalarAsync<string>(cs, ReceiptStagesSql, ids));
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal("1:2,3,4,5,6;2:6", await ScalarAsync<string>(cs, ReceiptStagesSql, ids));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        Assert.Equal(6L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_dream_pages WHERE owner_user_id=@owner", ids));
        Assert.Equal(6L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_write_candidates WHERE owner_user_id=@owner", ids));
    }
}
