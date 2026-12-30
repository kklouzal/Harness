namespace Harness.Server.Tests;

// The undo statements of one part of schema 63 for SchemaSixtyTwoRestore (the goal of a conversation).
public static class GoalSchemaRollback
{
    internal const string Steps = """

            DROP TRIGGER execution_scopes_pause_goal ON execution_scopes;
            DROP TRIGGER runs_pause_goal ON runs;
            DROP FUNCTION harness_pause_goal_after_stop(), harness_pause_goal_after_run();
            DROP TABLE conversation_goals;
            ALTER TABLE runtime_settings DROP COLUMN goal_maximum_follow_ups;
            DELETE FROM conversation_wakes WHERE kind='goal';
            ALTER TABLE conversation_wakes DROP CONSTRAINT conversation_wakes_kind_check;
            ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check
                CHECK (kind IN ('exec_job','timer','runtime','subagent','agent_message','team_wait','team_notice','ledger'));
        """;
}
