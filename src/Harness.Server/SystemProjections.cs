/// <summary>
/// The narrow definer functions behind instance-wide decisions (spec 8.2, 8.3). Row-level security binds
/// the serving role to one owner, but a shared limit or a journal's owners have to be read with none set. Each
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
        CREATE OR REPLACE FUNCTION harness_retirement_journal_owners() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$ SELECT DISTINCT owner_user_id FROM managed_attachment_retirements $fn$;
        -- The active accounts with work waiting in a claim queue: queued runs, queued background jobs, undelivered
        -- wakes. An idle worker pass is then this one statement instead of one owner transaction per account; the
        -- claim or schedule read still happens in each listed owner's transaction. Each reads only its queue's
        -- partial index, and returns account IDs only.
        CREATE OR REPLACE FUNCTION harness_owners_with_queued_runs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active' AND account.id IN (SELECT owner_user_id FROM runs WHERE status='queued')
            ORDER BY account.id
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_queued_exec_jobs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active' AND account.id IN (SELECT owner_user_id FROM exec_jobs WHERE status='queued')
            ORDER BY account.id
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_pending_wakes() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active' AND account.id IN (SELECT owner_user_id FROM conversation_wakes WHERE delivered_at IS NULL)
            ORDER BY account.id
            $fn$;
        DO $definers$
        DECLARE definer regprocedure;
        BEGIN
            FOR definer IN SELECT p.oid::regprocedure FROM pg_proc p
                WHERE p.pronamespace = current_schema()::regnamespace AND p.prosecdef
                  AND p.proname IN ('harness_exec_capacity', 'harness_retirement_journal_owners',
                      'harness_reject_retired_attachment_identity', 'harness_owners_with_queued_runs',
                      'harness_owners_with_queued_exec_jobs', 'harness_owners_with_pending_wakes')
            LOOP
                EXECUTE format('ALTER FUNCTION %s SET search_path = %I, pg_temp', definer, current_schema());
                EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC', definer);
            END LOOP;
        END $definers$;
        """;
}
