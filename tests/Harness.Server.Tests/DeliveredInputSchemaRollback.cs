namespace Harness.Server.Tests;

// Restores the schema-61 catalog from schema 62 (where in its run each later input was sent). The function stays: without
// the column only the earlier build's migration, which replaces it, may run next.
public static class DeliveredInputSchemaRollback
{
    internal const string RestoreSchemaSixtyOneSql = MovedCommandSchemaRollback.RestoreSchemaSixtyTwoSql + LongReportSchemaRollback.RestoreSchemaSixtyTwoSql + """
        DO $restore61$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 62 THEN RETURN; END IF;
            ALTER TABLE messages DROP COLUMN delivered_inputs;
            UPDATE harness_schema_version SET version=61;
        END $restore61$;
        """;
}
