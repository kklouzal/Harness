namespace Harness.Server.Tests;

// Takes the goal of a conversation (schema 63) out of the catalog again. Schema 63 has a part from each of several features: this
// one also runs after another part's rollback has already set the version to 62.
public static class GoalSchemaRollback
{
    internal const string RestoreSchemaSixtyTwoSql = """
        DO $restore62$ BEGIN
            IF (SELECT version FROM harness_schema_version) NOT IN (62, 63) THEN RETURN; END IF;
            DROP TRIGGER IF EXISTS execution_scopes_pause_goal ON execution_scopes;
            DROP TRIGGER IF EXISTS runs_pause_goal ON runs;
            DROP FUNCTION IF EXISTS harness_pause_goal_after_stop(), harness_pause_goal_after_run();
            DROP TABLE IF EXISTS conversation_goals;
            ALTER TABLE runtime_settings DROP COLUMN IF EXISTS goal_maximum_follow_ups;
            DELETE FROM conversation_wakes WHERE kind='goal';
            ALTER TABLE conversation_wakes DROP CONSTRAINT conversation_wakes_kind_check;
            ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check
                CHECK (kind IN ('exec_job','timer','runtime','subagent','agent_message','team_wait','team_notice','ledger'));
            UPDATE harness_schema_version SET version=62;
        END $restore62$;
        """;
}
