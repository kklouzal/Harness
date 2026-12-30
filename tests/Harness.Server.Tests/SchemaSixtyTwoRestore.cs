namespace Harness.Server.Tests;

// Restores the schema-62 catalog from schema 63: one step with the undo statements of every part of schema 63, so that
// no part leaves the database at version 62 while another part's changes are still in it.
public static class SchemaSixtyTwoRestore
{
    internal const string Sql = SchemaSixtyThreeRestore.Sql + """
        DO $restore62$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 63 THEN RETURN; END IF;

        """
        + LargeSkillSchemaRollback.Steps
        + McpSelectionRevisionSchemaRollback.Steps
        + HeartbeatSchemaRollback.Steps
        + SubagentLimitsSchemaRollback.Steps
        + MovedCommandSchemaRollback.Steps
        // Before the reports: their length check knows no goal events.
        + GoalSchemaRollback.Steps
        + LongReportSchemaRollback.Steps
        + """

            UPDATE harness_schema_version SET version=62;
        END $restore62$;
        """;
}
