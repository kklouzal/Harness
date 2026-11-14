// Dreaming's page stages in the schema. Schema 30 added a fourth stage, the skill review, after three memory reviews;
// schema 31 (owner decision 2026-11-13) keeps two: one memory review (stage 1), then the skill review (stage 2,
// DreamSkillStage). Pages are created in the schema-4 shape (DatabaseInitializer) and converted here, so a fresh
// database and an upgraded one reach the same catalog; the conversion runs once, while stage_three_completed_at exists.
internal static class DreamStagesSchema
{
    // A page is open while completed_at IS NULL. stage_one_completed_at marks the finished memory review (a page that does
    // not take the skill stage completes with it); stage_two_completed_at the finished skill review.
    //
    // On a schema-29 or schema-30 database the conversion keeps every page, Wiki page, passage and write candidate:
    // - a page that finished the memory review (old stage 3) keeps that time as its memory review's, and its skill stage
    //   (old stage 4) becomes stage 2, open or finished as it was;
    // - a page mid-way through the old focused reviews 2-3 already took stage 1's review: its memory review is marked done
    //   and the page closes (its remaining focused reviews are dropped; the owner re-dreams every transcript later);
    // - a page in stage 1 keeps its cursor and continues with the one memory review;
    // - receipts of old stages 2-3 are deleted (each message keeps its stage-1 receipt), skill-stage receipts become stage 2.
    // Write candidates lose dream_stage, which nothing read; every historical row stays valid.
    internal const string SchemaSql = """
        DO $dream_stages$
        DECLARE stale record;
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='memory_dream_pages'::regclass
                    AND attname='stage_three_completed_at' AND NOT attisdropped) THEN
                -- Schema 30's columns, for a schema-29 database (same order as schema 30 added them).
                ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS stage_four_completed_at timestamp with time zone;
                ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS completed_at timestamp with time zone;
                -- Every check that names a stage number or a removed stage column is replaced below.
                FOR stale IN SELECT conname FROM pg_constraint
                        WHERE conrelid='memory_dream_pages'::regclass AND contype='c'
                          AND pg_get_constraintdef(oid) ~ '(current_stage|stage_retry_stage|stage_three_completed_at|stage_four_completed_at)'
                LOOP
                    EXECUTE format('ALTER TABLE memory_dream_pages DROP CONSTRAINT %I', stale.conname);
                END LOOP;
                UPDATE memory_dream_pages SET
                    stage_one_completed_at=CASE WHEN current_stage=1 THEN NULL
                        ELSE COALESCE(stage_three_completed_at, stage_one_completed_at) END,
                    stage_two_completed_at=stage_four_completed_at,
                    completed_at=CASE WHEN current_stage IN (2, 3)
                        THEN COALESCE(completed_at, stage_three_completed_at, clock_timestamp()) ELSE completed_at END,
                    stage_item_cursor=CASE WHEN current_stage IN (2, 3) THEN 0 ELSE stage_item_cursor END,
                    stage_character_offset=CASE WHEN current_stage IN (2, 3) THEN 0 ELSE stage_character_offset END,
                    stage_chunk_limit=CASE WHEN current_stage IN (2, 3) THEN NULL ELSE stage_chunk_limit END,
                    -- A retry range tagged with the page's own open stage carries over; stale tags go.
                    stage_retry_stage=CASE WHEN stage_retry_stage=current_stage AND current_stage IN (1, 4)
                        THEN CASE WHEN current_stage=4 THEN 2 ELSE 1 END END,
                    stage_retry_until_item=CASE WHEN stage_retry_stage=current_stage AND current_stage IN (1, 4)
                        THEN stage_retry_until_item END,
                    current_stage=CASE WHEN current_stage=4 THEN 2 ELSE 1 END,
                    updated_at=CASE WHEN current_stage IN (2, 3) AND completed_at IS NULL
                        THEN clock_timestamp() ELSE updated_at END;
                ALTER TABLE memory_dream_receipts DROP CONSTRAINT memory_dream_receipts_stage_check;
                DELETE FROM memory_dream_receipts WHERE stage IN (2, 3);
                UPDATE memory_dream_receipts SET stage=2 WHERE stage=4;
                ALTER TABLE memory_dream_receipts ADD CONSTRAINT memory_dream_receipts_stage_check
                    CHECK (stage BETWEEN 1 AND 2);
                ALTER TABLE memory_dream_pages DROP COLUMN stage_three_completed_at,
                    DROP COLUMN stage_four_completed_at,
                    ADD CONSTRAINT memory_dream_pages_current_stage_check CHECK (current_stage BETWEEN 1 AND 2),
                    ADD CONSTRAINT memory_dream_pages_stage_state_check CHECK (
                        (current_stage=1 AND stage_two_completed_at IS NULL
                            AND (stage_one_completed_at IS NULL) = (completed_at IS NULL))
                        OR (current_stage=2 AND stage_one_completed_at IS NOT NULL
                            AND (stage_two_completed_at IS NULL) = (completed_at IS NULL))),
                    ADD CONSTRAINT memory_dream_pages_stage_retry_check
                        CHECK ((stage_retry_stage IS NULL) = (stage_retry_until_item IS NULL)
                            AND (stage_retry_stage IS NULL
                                OR (stage_retry_stage BETWEEN 1 AND 2 AND stage_retry_until_item > 0)));
            END IF;
        END $dream_stages$;
        -- Schema 30 replaced the due-page indexes with open-page ones.
        DROP INDEX IF EXISTS memory_dream_pages_due_idx;
        DROP INDEX IF EXISTS memory_dream_pages_conversation_due_idx;
        CREATE INDEX IF NOT EXISTS memory_dream_pages_open_idx
            ON memory_dream_pages (available_at, created_at, id)
            WHERE completed_at IS NULL;
        CREATE INDEX IF NOT EXISTS memory_dream_pages_conversation_open_idx
            ON memory_dream_pages (
                owner_user_id, conversation_id, available_at, created_at, id)
            WHERE completed_at IS NULL;
        -- Dropping dream_stage drops its check and the index that named it (both created before schema 31).
        ALTER TABLE memory_write_candidates DROP COLUMN IF EXISTS dream_stage;
        CREATE INDEX IF NOT EXISTS memory_write_candidates_dream_page_idx
            ON memory_write_candidates (dream_page_id, updated_at)
            WHERE origin='dream' AND dream_page_id IS NOT NULL;
        """;
}
