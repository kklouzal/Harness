using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Schema 67: a conversation that was branched from an earlier point of another one (docs/context.md "Branch"). Its history is
/// a copy with rows of its own; what a copy must not do again (be evidence, be announced) is decided by copied_from_id.
/// </summary>
internal static class ConversationBranchSchema
{
    /// <summary>For deleting conversations: a branch takes the bytes of its original's files over, some hundred MB in a long chat.</summary>
    internal const int DeleteTimeoutSeconds = 300;

    internal const string Sql = """
        -- The original goes on by itself: its deletion only ends the link.
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS branched_from_conversation_id uuid
            REFERENCES conversations(id) ON DELETE SET NULL;
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS branched_from_message_id uuid;
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS branch_request_id text
            CHECK (char_length(branch_request_id) BETWEEN 1 AND 200);
        CREATE INDEX IF NOT EXISTS conversations_branched_from_idx ON conversations (branched_from_conversation_id)
            WHERE branched_from_conversation_id IS NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS conversations_branch_request_idx ON conversations (owner_user_id, branch_request_id)
            WHERE branch_request_id IS NOT NULL;

        -- The row this one is a copy of: the first original, also for a branch of a branch. Not a reference, because the
        -- original may go. A file sent again with a branch's draft is no copy of a message, so its row has none.
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS copied_from_id uuid;
        ALTER TABLE messages ADD COLUMN IF NOT EXISTS copied_from_id uuid;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS copied_from_id uuid;
        ALTER TABLE message_attachments ADD COLUMN IF NOT EXISTS copied_from_id uuid;
        CREATE INDEX IF NOT EXISTS tool_executions_copied_from_idx ON tool_executions (copied_from_id) WHERE copied_from_id IS NOT NULL;

        -- The native thread in provider_continuation_id is the original's: the branch's next turn forks it after this turn
        -- (NativeThreads). Any other thread, or none, ends that; the new thread has what the forked one had up to there.
        ALTER TABLE execution_scopes ADD COLUMN IF NOT EXISTS provider_continuation_fork_turn_id text;
        CREATE OR REPLACE FUNCTION harness_fork_settled() RETURNS trigger LANGUAGE plpgsql AS $fork_settled$
        BEGIN
            NEW.provider_continuation_fork_turn_id := NULL;
            IF NEW.provider_continuation_id IS NOT NULL THEN
                UPDATE runs SET provider_continuation_id=NEW.provider_continuation_id
                    WHERE execution_scope_id=NEW.id AND provider_continuation_id=OLD.provider_continuation_id;
                UPDATE skill_context_deliveries SET native_thread_id=NEW.provider_continuation_id
                    WHERE scope_id=NEW.id AND native_thread_id=OLD.provider_continuation_id;
            END IF;
            RETURN NEW;
        END $fork_settled$;
        DROP TRIGGER IF EXISTS execution_scopes_fork_settled ON execution_scopes;
        CREATE TRIGGER execution_scopes_fork_settled BEFORE UPDATE OF provider_continuation_id ON execution_scopes
            FOR EACH ROW WHEN (OLD.provider_continuation_fork_turn_id IS NOT NULL
                AND NEW.provider_continuation_id IS DISTINCT FROM OLD.provider_continuation_id)
            EXECUTE FUNCTION harness_fork_settled();

        -- A branch's file or preview has no bytes of its own: content_of names the row that holds them.
        ALTER TABLE message_attachments ALTER COLUMN content DROP NOT NULL;
        ALTER TABLE tool_media_previews ALTER COLUMN content DROP NOT NULL;
        ALTER TABLE message_attachments ADD COLUMN IF NOT EXISTS content_of uuid
            REFERENCES message_attachments(id) DEFERRABLE INITIALLY DEFERRED;
        ALTER TABLE tool_media_previews ADD COLUMN IF NOT EXISTS content_of uuid
            REFERENCES tool_media_previews(tool_execution_id) DEFERRABLE INITIALLY DEFERRED;
        CREATE INDEX IF NOT EXISTS message_attachments_content_of_idx ON message_attachments (content_of) WHERE content_of IS NOT NULL;
        CREATE INDEX IF NOT EXISTS tool_media_previews_content_of_idx ON tool_media_previews (content_of) WHERE content_of IS NOT NULL;
        DO $content_holder$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='message_attachments'::regclass
                AND conname='message_attachments_content_holder_check') THEN
                ALTER TABLE message_attachments ADD CONSTRAINT message_attachments_content_holder_check
                    CHECK ((content IS NULL) = (content_of IS NOT NULL));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='tool_media_previews'::regclass
                AND conname='tool_media_previews_content_holder_check') THEN
                ALTER TABLE tool_media_previews ADD CONSTRAINT tool_media_previews_content_holder_check
                    CHECK ((content IS NULL) = (content_of IS NOT NULL));
            END IF;
        END $content_holder$;

        -- The bytes stay as long as a row needs them: when their holder is deleted, one of the others takes them over, but
        -- none whose conversation is deleted with it (an agent's or an account's), which would only write them again.
        CREATE OR REPLACE FUNCTION harness_hand_over_attachment_content() RETURNS trigger LANGUAGE plpgsql AS $hand_over$
        DECLARE heir uuid;
        BEGIN
            SELECT file.id INTO heir FROM message_attachments file WHERE file.content_of=OLD.id
                AND EXISTS (SELECT 1 FROM conversations kept WHERE kept.id=file.conversation_id)
                ORDER BY file.created_at, file.id LIMIT 1 FOR UPDATE;
            IF FOUND THEN
                UPDATE message_attachments SET content=OLD.content, content_of=NULL WHERE id=heir;
                UPDATE message_attachments SET content_of=heir WHERE content_of=OLD.id;
            END IF;
            RETURN NULL;
        END $hand_over$;
        CREATE OR REPLACE FUNCTION harness_hand_over_preview_content() RETURNS trigger LANGUAGE plpgsql AS $hand_over$
        DECLARE heir uuid;
        BEGIN
            SELECT preview.tool_execution_id INTO heir FROM tool_media_previews preview WHERE preview.content_of=OLD.tool_execution_id
                AND EXISTS (SELECT 1 FROM tool_executions tool JOIN conversations kept ON kept.id=tool.conversation_id
                    WHERE tool.id=preview.tool_execution_id)
                ORDER BY preview.tool_execution_id LIMIT 1 FOR UPDATE;
            IF FOUND THEN
                UPDATE tool_media_previews SET content=OLD.content, content_of=NULL WHERE tool_execution_id=heir;
                UPDATE tool_media_previews SET content_of=heir WHERE content_of=OLD.tool_execution_id;
            END IF;
            RETURN NULL;
        END $hand_over$;
        DROP TRIGGER IF EXISTS message_attachments_hand_over ON message_attachments;
        CREATE TRIGGER message_attachments_hand_over AFTER DELETE ON message_attachments
            FOR EACH ROW WHEN (OLD.content_of IS NULL) EXECUTE FUNCTION harness_hand_over_attachment_content();
        DROP TRIGGER IF EXISTS tool_media_previews_hand_over ON tool_media_previews;
        CREATE TRIGGER tool_media_previews_hand_over AFTER DELETE ON tool_media_previews
            FOR EACH ROW WHEN (OLD.content_of IS NULL) EXECUTE FUNCTION harness_hand_over_preview_content();

        -- The ID of a branch's copy of a row. It keeps the first 64 bits, so rows of one time stay in the order they were
        -- sent in (prompts are ordered by created_at, id), and a reference is mapped like the row it names.
        CREATE OR REPLACE FUNCTION harness_branch_id(p_branch uuid, p_source uuid) RETURNS uuid
            LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $branch_id$
            SELECT encode(substring(uuid_send(p_source) FROM 1 FOR 8)
                || set_byte(digest.part, 0, (get_byte(digest.part, 0) & 63) | 128), 'hex')::uuid
            FROM (SELECT substring(sha256(uuid_send(p_branch) || uuid_send(p_source)) FROM 1 FOR 8) AS part) digest
        $branch_id$;

        -- A copy is no new evidence and no activity. These replace the triggers that the base schema makes on every migration.
        DROP TRIGGER IF EXISTS messages_enqueue_memory_index ON messages;
        CREATE TRIGGER messages_enqueue_memory_index
            AFTER INSERT OR UPDATE OF content, role, conversation_id, owner_user_id ON messages
            FOR EACH ROW WHEN (NEW.copied_from_id IS NULL) EXECUTE FUNCTION harness_enqueue_memory_index();
        DROP TRIGGER IF EXISTS message_attachments_enqueue_memory_index ON message_attachments;
        CREATE TRIGGER message_attachments_enqueue_memory_index
            -- Not of content: the sha256 changes with it, and a file that takes its bytes over is still the same file.
            AFTER INSERT OR UPDATE OF message_id, ordinal, original_file_name, kind, media_type, byte_length, sha256
            ON message_attachments
            FOR EACH ROW WHEN (NEW.copied_from_id IS NULL) EXECUTE FUNCTION harness_enqueue_attachment_memory_index();
        DROP TRIGGER IF EXISTS message_attachments_deleted_memory_index ON message_attachments;
        CREATE TRIGGER message_attachments_deleted_memory_index AFTER DELETE ON message_attachments
            FOR EACH ROW WHEN (OLD.copied_from_id IS NULL) EXECUTE FUNCTION harness_enqueue_attachment_memory_index();
        DROP TRIGGER IF EXISTS runs_directory_activity ON runs;
        CREATE TRIGGER runs_directory_activity AFTER INSERT ON runs
            FOR EACH ROW WHEN (NEW.copied_from_id IS NULL) EXECUTE FUNCTION harness_notify_conversation_activity();
        """;

    /// <summary>
    /// Schema 71: branches of project conversations take the original's checkpoints over (docs/coding.md "Branch a conversation").
    /// The copied messages and the commits name them by the original's ID, which is the first original's for a branch of a
    /// branch too. Null for every checkpoint a conversation recorded itself, so existing rows stay as they are.
    /// </summary>
    internal const string CheckpointsSql = "ALTER TABLE coding_checkpoints ADD COLUMN IF NOT EXISTS copied_from_id uuid;";
}
