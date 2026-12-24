namespace Harness.Server.Tests;

// Restores the schema-60 catalog from schema 61 (chats that move into a coding project).
public static class ChatMoveSchemaRollback
{
    internal const string RestoreSchemaSixtySql = DeliveredInputSchemaRollback.RestoreSchemaSixtyOneSql + """

        DO $restore60$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 61 THEN RETURN; END IF;
            ALTER TABLE coding_conversations DROP COLUMN moved_from_chat_at, DROP COLUMN moved_root, DROP COLUMN chat_files_carried_at;
            UPDATE harness_schema_version SET version=60;
        END $restore60$;
        """;
}
