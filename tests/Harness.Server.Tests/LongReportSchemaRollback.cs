namespace Harness.Server.Tests;

// Takes what schema 63 added for reports that arrive whole out of the catalog again. Schema 63 has a part from each of several
// features: this one also runs after another part's rollback has already set the version to 62.
public static class LongReportSchemaRollback
{
    internal const string RestoreSchemaSixtyTwoSql = """
        DO $restore62$ BEGIN
            IF (SELECT version FROM harness_schema_version) NOT IN (62, 63) THEN RETURN; END IF;
            -- The index goes with its column.
            ALTER TABLE conversation_wakes DROP COLUMN IF EXISTS offered_run_id, DROP COLUMN IF EXISTS part_ends, DROP COLUMN IF EXISTS part_run_id;
            ALTER TABLE conversation_wakes DROP CONSTRAINT conversation_wakes_content_check;
            ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_content_check CHECK (
                content=btrim(content) AND char_length(content) BETWEEN 1
                    AND CASE kind WHEN 'subagent' THEN 10000 WHEN 'agent_message' THEN 17000 ELSE 2000 END);
            ALTER TABLE team_messages DROP CONSTRAINT team_messages_body_check;
            ALTER TABLE team_messages ADD CONSTRAINT team_messages_body_check CHECK (body = btrim(body) AND char_length(body) BETWEEN 1 AND 16000);
            ALTER TABLE subagent_tasks DROP CONSTRAINT IF EXISTS subagent_tasks_summary_check;
            ALTER TABLE subagent_tasks ADD CONSTRAINT subagent_tasks_summary_check CHECK(char_length(summary) BETWEEN 1 AND 8000);
            UPDATE harness_schema_version SET version=62;
        END $restore62$;
        """;
}
