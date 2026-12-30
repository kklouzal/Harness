namespace Harness.Server.Tests;

// Restores the schema-63 catalog from schema 64: one step with the undo statements of every part of schema 64, so that
// no part leaves the database at version 63 while another part's changes are still in it.
public static class SchemaSixtyThreeRestore
{
    internal const string Sql = SchemaSixtyFourRestore.Sql + """
        DO $restore63$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 64 THEN RETURN; END IF;

        """
        + DeviceTeamSchemaRollback.Steps
        + SchemaSixtyThreeTranscriptUndo.Sql
        + SubagentNumberSchemaRollback.Steps
        + MovedCommandWaitSchemaRollback.Steps
        + """

            UPDATE harness_schema_version SET version=63;
        END $restore63$;

        """;
}
