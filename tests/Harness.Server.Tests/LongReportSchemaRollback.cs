namespace Harness.Server.Tests;

// The undo statements of one part of schema 63 for SchemaSixtyTwoRestore (reports that arrive whole).
public static class LongReportSchemaRollback
{
    internal const string Steps = """

            -- The index goes with its column.
            ALTER TABLE conversation_wakes DROP COLUMN offered_run_id, DROP COLUMN part_ends, DROP COLUMN part_run_id;
            ALTER TABLE conversation_wakes DROP CONSTRAINT conversation_wakes_content_check;
            ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_content_check CHECK (
                content=btrim(content) AND char_length(content) BETWEEN 1
                    AND CASE kind WHEN 'subagent' THEN 10000 WHEN 'agent_message' THEN 17000 ELSE 2000 END);
            ALTER TABLE team_messages DROP CONSTRAINT team_messages_body_check;
            ALTER TABLE team_messages ADD CONSTRAINT team_messages_body_check CHECK (body = btrim(body) AND char_length(body) BETWEEN 1 AND 16000);
            ALTER TABLE subagent_tasks ADD CONSTRAINT subagent_tasks_summary_check CHECK(char_length(summary) BETWEEN 1 AND 8000);
        """;
}
