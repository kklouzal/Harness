namespace Harness.Server.Tests;

// Restores the schema-65 catalog from schema 67: a branch stays as an ordinary conversation with files of its own.
public static class ConversationBranchSchemaRollback
{
    internal const string Sql = """
        DO $restore65$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 67 THEN RETURN; END IF;
            UPDATE execution_scopes SET provider_continuation_id=NULL WHERE provider_continuation_fork_turn_id IS NOT NULL;
            DROP TRIGGER execution_scopes_fork_settled ON execution_scopes;
            DROP FUNCTION harness_fork_settled();
            ALTER TABLE execution_scopes DROP COLUMN provider_continuation_fork_turn_id;
            DROP TRIGGER message_attachments_hand_over ON message_attachments;
            DROP TRIGGER tool_media_previews_hand_over ON tool_media_previews;
            DROP FUNCTION harness_hand_over_attachment_content();
            DROP FUNCTION harness_hand_over_preview_content();
            DROP FUNCTION harness_branch_id(uuid, uuid);
            ALTER TABLE message_attachments DROP CONSTRAINT message_attachments_content_holder_check;
            ALTER TABLE tool_media_previews DROP CONSTRAINT tool_media_previews_content_holder_check;
            UPDATE message_attachments file SET content=holder.content FROM message_attachments holder WHERE holder.id=file.content_of;
            UPDATE tool_media_previews preview SET content=holder.content FROM tool_media_previews holder WHERE holder.tool_execution_id=preview.content_of;
            DROP TRIGGER messages_enqueue_memory_index ON messages;
            DROP TRIGGER message_attachments_enqueue_memory_index ON message_attachments;
            DROP TRIGGER message_attachments_deleted_memory_index ON message_attachments;
            DROP TRIGGER runs_directory_activity ON runs;
            SET CONSTRAINTS ALL IMMEDIATE;
            ALTER TABLE message_attachments DROP COLUMN content_of, DROP COLUMN copied_from_id, ALTER COLUMN content SET NOT NULL;
            ALTER TABLE tool_media_previews DROP COLUMN content_of, ALTER COLUMN content SET NOT NULL;
            ALTER TABLE runs DROP COLUMN copied_from_id;
            ALTER TABLE messages DROP COLUMN copied_from_id;
            ALTER TABLE tool_executions DROP COLUMN copied_from_id;
            ALTER TABLE conversations DROP COLUMN branched_from_conversation_id, DROP COLUMN branched_from_message_id, DROP COLUMN branch_request_id;
            CREATE TRIGGER messages_enqueue_memory_index AFTER INSERT OR UPDATE OF content, role, conversation_id, owner_user_id ON messages
                FOR EACH ROW EXECUTE FUNCTION harness_enqueue_memory_index();
            CREATE TRIGGER message_attachments_enqueue_memory_index
                AFTER INSERT OR UPDATE OF message_id, ordinal, original_file_name, kind, media_type, byte_length, sha256, content OR DELETE ON message_attachments
                FOR EACH ROW EXECUTE FUNCTION harness_enqueue_attachment_memory_index();
            IF to_regprocedure('harness_notify_conversation_activity()') IS NOT NULL THEN
                CREATE TRIGGER runs_directory_activity AFTER INSERT ON runs FOR EACH ROW EXECUTE FUNCTION harness_notify_conversation_activity();
            END IF;
            UPDATE harness_schema_version SET version=65;
        END $restore65$;

        """;
}
