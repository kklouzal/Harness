namespace Harness.Server.Tests;

// The undo statements of one part of schema 64 for SchemaSixtyThreeRestore (the user's number of subagents).
public static class SubagentNumberSchemaRollback
{
    internal const string Steps = """

            DROP TABLE subagent_number_frames;
            DROP TRIGGER execution_scopes_window_subagent_number ON execution_scopes;
            DROP FUNCTION harness_new_window_subagent_number();
            ALTER TABLE execution_scopes DROP COLUMN prompt_subagent_number;
            ALTER TABLE conversations DROP COLUMN subagent_number;
            ALTER TABLE agents DROP COLUMN subagent_number;
        """;
}
