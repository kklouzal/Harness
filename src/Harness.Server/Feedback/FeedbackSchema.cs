/// <summary>
/// Schema 10: user feedback (docs/design/feedback.md). One row per submission and its PNG screenshots, stored in the
/// database beside it: a screenshot belongs to no agent, conversation or workspace, so the managed attachment store
/// (message_attachments, which requires all three) does not fit. Row-level security lets a submitter create and read
/// their own feedback and an active Administrator read all of it and change its status and note
/// (<see cref="RowLevelSecurity.FeedbackTables"/>). Deleting an account deletes its feedback through the cascade.
/// Applied after the schema-9 step, so a fresh schema and a migrated one have the same column order.
/// </summary>
internal static class FeedbackSchema
{
    internal static readonly string Sql = $$"""
        CREATE TABLE IF NOT EXISTS feedback (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            category text NOT NULL CONSTRAINT feedback_category_check
                CHECK (category IN ({{FeedbackContract.SqlList(FeedbackContract.Categories)}})),
            body text NOT NULL CONSTRAINT feedback_body_check
                CHECK (body = btrim(body) AND char_length(body) BETWEEN 1 AND {{FeedbackContract.MaximumBodyLength}}),
            -- The submitter's optional diagnostic context, validated and rebuilt by the server (FeedbackContext).
            context jsonb CONSTRAINT feedback_context_check
                CHECK (jsonb_typeof(context) = 'object' AND octet_length(context::text) <= {{FeedbackContract.MaximumStoredContextBytes}}),
            status text NOT NULL DEFAULT 'new' CONSTRAINT feedback_status_check
                CHECK (status IN ({{FeedbackContract.SqlList(FeedbackContract.Statuses)}})),
            -- Set only with status duplicate. The original's deletion (its submitter's account deletion) clears it, so a
            -- duplicate may outlive what it duplicated; it still reads as a duplicate.
            duplicate_of uuid REFERENCES feedback (id) ON DELETE SET NULL,
            admin_note text CONSTRAINT feedback_admin_note_check
                CHECK (char_length(admin_note) BETWEEN 1 AND {{FeedbackContract.MaximumAdminNoteLength}}),
            status_changed_by uuid REFERENCES users (id) ON DELETE SET NULL,
            status_changed_at timestamptz,
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT feedback_duplicate_check CHECK (duplicate_of IS NULL OR (status = 'duplicate' AND duplicate_of <> id))
        );
        CREATE INDEX IF NOT EXISTS feedback_owner_created_idx ON feedback (owner_user_id, created_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS feedback_created_idx ON feedback (created_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS feedback_duplicate_of_idx ON feedback (duplicate_of) WHERE duplicate_of IS NOT NULL;

        -- At most MaximumScreenshots of at most MaximumScreenshotBytes each, so a submission's total is bounded here too.
        CREATE TABLE IF NOT EXISTS feedback_screenshots (
            id uuid PRIMARY KEY,
            feedback_id uuid NOT NULL REFERENCES feedback (id) ON DELETE CASCADE,
            ordinal integer NOT NULL CHECK (ordinal BETWEEN 0 AND {{FeedbackContract.MaximumScreenshots - 1}}),
            width integer NOT NULL CHECK (width BETWEEN 1 AND {{FeedbackContract.MaximumScreenshotSide}}),
            height integer NOT NULL CHECK (height BETWEEN 1 AND {{FeedbackContract.MaximumScreenshotSide}}),
            byte_length integer NOT NULL CHECK (byte_length BETWEEN 1 AND {{FeedbackContract.MaximumScreenshotBytes}}),
            content bytea NOT NULL CHECK (octet_length(content) = byte_length),
            UNIQUE (feedback_id, ordinal)
        );
        -- PNG is already compressed: store it out of line without another compression attempt.
        -- Only when it differs, so a repeated migration takes no lock.
        DO $feedback_storage$ BEGIN
            IF (SELECT attstorage FROM pg_attribute WHERE attrelid = 'feedback_screenshots'::regclass AND attname = 'content') <> 'e' THEN
                ALTER TABLE feedback_screenshots ALTER COLUMN content SET STORAGE EXTERNAL;
            END IF;
        END $feedback_storage$;
        """;
}
