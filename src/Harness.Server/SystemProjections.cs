/// <summary>
/// The narrow definer functions behind instance-wide decisions (spec 8.2, 8.3). Row-level security binds
/// the serving role to one owner, but a shared limit or a project's owner has to be read with none set. Each
/// function returns only what its name says: counts or an account id, never a private row.
/// </summary>
internal static class SystemProjections
{
    internal static readonly string Sql = $$"""
        CREATE OR REPLACE FUNCTION harness_exec_capacity() RETURNS TABLE (
                running_finite bigint, running_service bigint, queued bigint, service_total bigint,
                occupied_finite bigint, occupied_service bigint, quarantined_finite bigint, quarantined_service bigint)
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT count(*) FILTER (WHERE status='running' AND timeout_seconds<>-1),
                   count(*) FILTER (WHERE status='running' AND timeout_seconds=-1),
                   count(*) FILTER (WHERE status='queued'),
                   count(*) FILTER (WHERE timeout_seconds=-1),
                   count(*) FILTER (WHERE {{ExecJobSchedulingPolicy.OccupiedSql}} AND timeout_seconds<>-1),
                   count(*) FILTER (WHERE {{ExecJobSchedulingPolicy.OccupiedSql}} AND timeout_seconds=-1),
                   count(*) FILTER (WHERE {{ExecJobSchedulingPolicy.OccupiedSql}} AND status<>'running' AND timeout_seconds<>-1),
                   count(*) FILTER (WHERE {{ExecJobSchedulingPolicy.OccupiedSql}} AND status<>'running' AND timeout_seconds=-1)
            FROM exec_jobs WHERE status='queued' OR {{ExecJobSchedulingPolicy.OccupiedSql}}
            $fn$;
        CREATE OR REPLACE FUNCTION harness_project_owner(p_project uuid) RETURNS uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$ SELECT owner_user_id FROM projects WHERE id = p_project $fn$;
        CREATE OR REPLACE FUNCTION harness_retirement_journal_owners() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$ SELECT DISTINCT owner_user_id FROM managed_attachment_retirements $fn$;
        DO $definers$
        DECLARE definer regprocedure;
        BEGIN
            FOR definer IN SELECT p.oid::regprocedure FROM pg_proc p
                WHERE p.pronamespace = current_schema()::regnamespace AND p.prosecdef
                  AND p.proname IN ('harness_exec_capacity', 'harness_project_owner', 'harness_retirement_journal_owners',
                      'harness_reject_retired_attachment_identity')
            LOOP
                EXECUTE format('ALTER FUNCTION %s SET search_path = %I, pg_temp', definer, current_schema());
                EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC', definer);
            END LOOP;
        END $definers$;
        """;
}
