namespace Harness.Server.Tests;

// Restores the schema-65 catalog from schema 68: jobs do not know that a turn waits for them, and a member waits only for a running one.
public static class SchemaSixtyFiveRestore
{
    internal const string Sql = """
        DO $restore65$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 68 THEN RETURN; END IF;
            ALTER TABLE exec_jobs DROP COLUMN yielded;
            EXECUTE replace(pg_get_functiondef('harness_member_waits_for_children()'::regprocedure),
                'command.status IN (''queued'',''running'')', 'command.status = ''running''');
            UPDATE harness_schema_version SET version=65;
        END $restore65$;

        """;
}
