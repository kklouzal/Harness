namespace Harness.Server.Tests;

// Restores the schema-62 catalog from schema 63 (the revision of a conversation's MCP selection).
public static class McpSelectionRevisionSchemaRollback
{
    internal const string RestoreSchemaSixtyTwoSql = """
        DO $restore62$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 63 THEN RETURN; END IF;
            DROP FUNCTION harness_mcp_selection_revision(uuid);
            ALTER TABLE mcp_conversation_servers DROP COLUMN revision, DROP COLUMN changed_at;
            ALTER TABLE runs DROP COLUMN mcp_selection_revision;
            DELETE FROM tool_result_notes WHERE kind='McpTools';
            ALTER TABLE tool_result_notes DROP CONSTRAINT tool_result_notes_kind_check;
            ALTER TABLE tool_result_notes ADD CONSTRAINT tool_result_notes_kind_check
                CHECK(kind IN ('MemoryPressure','CpuPressure','MemoryAndCpuPressure','LeadReminder'));
            UPDATE harness_schema_version SET version=62;
        END $restore62$;
        """;
}
