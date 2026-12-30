namespace Harness.Server.Tests;

// The undo statements of one part of schema 63 for SchemaSixtyTwoRestore (the revision of a conversation's MCP selection).
public static class McpSelectionRevisionSchemaRollback
{
    internal const string Steps = """

            DROP FUNCTION harness_mcp_selection_revision(uuid);
            ALTER TABLE mcp_conversation_servers DROP COLUMN revision, DROP COLUMN changed_at;
            ALTER TABLE runs DROP COLUMN mcp_selection_revision;
            DELETE FROM tool_result_notes WHERE kind='McpTools';
            ALTER TABLE tool_result_notes DROP CONSTRAINT tool_result_notes_kind_check;
            ALTER TABLE tool_result_notes ADD CONSTRAINT tool_result_notes_kind_check
                CHECK(kind IN ('MemoryPressure','CpuPressure','MemoryAndCpuPressure','LeadReminder'));
        """;
}
