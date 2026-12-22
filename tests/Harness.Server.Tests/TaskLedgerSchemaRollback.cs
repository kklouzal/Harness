namespace Harness.Server.Tests;

// Restores the schema-58 catalog from schema 59 (the task ledger), the first step of every older restore chain.
public static class TaskLedgerSchemaRollback
{
    internal const string RestoreSchemaFiftyEightSql = """
        DO $restore58$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 59 THEN RETURN; END IF;
            DROP TABLE task_ledger_revisions;
            ALTER TABLE runtime_settings DROP COLUMN task_ledger_enabled, DROP COLUMN task_ledger_maximum_continuations;
            DELETE FROM conversation_wakes WHERE kind='ledger';
            ALTER TABLE conversation_wakes DROP CONSTRAINT conversation_wakes_kind_check;
            ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check
                CHECK (kind IN ('exec_job','timer','runtime','subagent','agent_message','team_wait','team_notice'));
            DROP FUNCTION harness_run_tool_exclusions(uuid, uuid);
            ALTER FUNCTION harness_run_channel_exclusions(uuid, uuid) RENAME TO harness_run_tool_exclusions;
            UPDATE harness_schema_version SET version=58;
        END $restore58$;
        """;
}
