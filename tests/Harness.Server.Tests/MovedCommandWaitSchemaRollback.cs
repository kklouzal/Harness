namespace Harness.Server.Tests;

// Undoes schema 64's change to the function that makes a subagent wait: schema 63's did not know commands that moved to the background.
internal static class MovedCommandWaitSchemaRollback
{
    internal const string Steps = """
            EXECUTE regexp_replace(pg_get_functiondef('harness_member_waits_for_children()'::regprocedure),
                '\s+OR EXISTS \(SELECT 1 FROM exec_jobs command.*harness_activation_live\(origin\.id\)\)\s*\) THEN', ') THEN');
            IF pg_get_functiondef('harness_member_waits_for_children()'::regprocedure) LIKE '%exec_jobs%' THEN
                RAISE EXCEPTION 'schema 64''s wait for a moved command is still in harness_member_waits_for_children()';
            END IF;
        """;
}
