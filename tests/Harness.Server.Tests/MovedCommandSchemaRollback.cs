namespace Harness.Server.Tests;

// Restores the schema-62 catalog from schema 63 (running commands moved to the background).
public static class MovedCommandSchemaRollback
{
    internal const string RestoreSchemaSixtyTwoSql = """
        DO $restore62$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 63 THEN RETURN; END IF;
            ALTER TABLE exec_jobs DROP COLUMN moved;
            ALTER TABLE agents DROP COLUMN background_after_seconds;
            UPDATE harness_schema_version SET version=62;
        END $restore62$;
        """;
}
