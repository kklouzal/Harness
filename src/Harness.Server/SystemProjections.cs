/// <summary>
/// The narrow definer functions behind instance-wide decisions (spec 8.2, 8.3). Row-level security binds
/// the serving role to one owner, but a shared limit or a journal's owners have to be read with none set. Each
/// function returns only what its name says: counts, an account id, or that work waits, never a private row.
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
        -- A run paused for its provider whose provider answered again (provider_wait_resume_at) is claimable as well.
        CREATE OR REPLACE FUNCTION harness_owners_with_queued_runs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active' AND (account.id IN (SELECT owner_user_id FROM runs WHERE status='queued')
                OR account.id IN (SELECT owner_user_id FROM runs
                    WHERE provider_wait_since IS NOT NULL AND provider_wait_resume_at IS NOT NULL))
            ORDER BY account.id
            $fn$;
        -- Accounts in any state with a run paused for a provider outage (ProviderOutage.cs): resume, end and startup recovery.
        CREATE OR REPLACE FUNCTION harness_owners_with_paused_runs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT DISTINCT owner_user_id FROM runs WHERE provider_wait_since IS NOT NULL ORDER BY owner_user_id
            $fn$;
        -- Accounts in any state with a Cloak outage notice to post or remove (ChannelOutageNotices): a paused run that a
        -- channel message started, or a run whose notice is still posted.
        CREATE OR REPLACE FUNCTION harness_owners_with_provider_wait_notices() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT DISTINCT owner_user_id FROM runs
            WHERE provider_wait_notice IS NOT NULL
               OR (provider_wait_since IS NOT NULL AND provider_wait_resume_at IS NULL AND channel_origin_event_id IS NOT NULL)
            ORDER BY owner_user_id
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
        -- The same for the background workers that used to open an owner transaction per account on every idle pass.
        -- Each returns a superset of the accounts its worker's pass can find
        -- work for, in the account states the worker visits: the index worker starts work only for active
        -- accounts; subagent reconciliation and device-job following also settle what a disabled account left.
        CREATE OR REPLACE FUNCTION harness_owners_with_memory_index_jobs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active'
              AND EXISTS (SELECT 1 FROM memory_index_jobs job WHERE job.owner_user_id=account.id AND job.quarantined_at IS NULL)
            ORDER BY account.id
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_subagent_work() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.id IN (SELECT owner_user_id FROM subagent_tasks WHERE reported_at IS NULL)
               -- Live members retire after inactivity (SubagentStore.ReconcileAsync).
               OR account.id IN (SELECT owner_user_id FROM team_members WHERE retired_at IS NULL)
            ORDER BY account.id
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_device_jobs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.id IN (SELECT owner_user_id FROM exec_jobs
                WHERE device_id IS NOT NULL AND status='running' AND device_job_id IS NOT NULL)
            ORDER BY account.id
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_enabled_esphome_voice() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT DISTINCT voice.owner_user_id FROM esphome_voice_devices voice
            JOIN users account ON account.id=voice.owner_user_id AND account.state='active'
            WHERE voice.enabled
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_unsettled_esphome_voice(p_starting boolean) RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT DISTINCT r.owner_user_id FROM runs r
            WHERE r.esphome_voice_device_id IS NOT NULL AND r.status IN ('queued','running')
              AND ((p_starting AND r.request_id LIKE 'esphome:%') OR
                   NOT harness_esphome_voice_current(r.owner_user_id,r.esphome_voice_device_id,r.esphome_voice_revision))
            $fn$;
        -- The active accounts the slower workers visit: a project on remote storage (ProjectStorageMonitor), due upstream work
        -- (UpstreamWorker), and an ended scheduled run whose delivery is undecided (CronDeliveryWorker).
        CREATE OR REPLACE FUNCTION harness_owners_with_remote_projects() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active' AND account.id IN (SELECT owner_user_id FROM projects WHERE storage_kind <> 'local')
            ORDER BY account.id
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_due_upstream_work() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active'
              AND (account.id IN (SELECT owner_user_id FROM project_pull_requests WHERE next_poll_at <= clock_timestamp())
                OR account.id IN (SELECT owner_user_id FROM project_pull_requests WHERE next_push_at <= clock_timestamp())
                OR account.id IN (SELECT owner_user_id FROM project_upstreams WHERE next_fetch_at <= clock_timestamp()))
            ORDER BY account.id
            $fn$;
        -- Accounts in any state that own a scheduled job: retirement is deletion cleanup, and the schedule reads the active ones.
        CREATE OR REPLACE FUNCTION harness_owners_with_cron_jobs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE EXISTS (SELECT 1 FROM cron_jobs j WHERE j.owner_user_id=account.id)
            ORDER BY account.id
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_undecided_cron_runs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active' AND account.id IN (
                SELECT j.owner_user_id FROM cron_job_runs cr
                JOIN cron_jobs j ON j.id=cr.cron_job_id AND ({{CronDelivery.DeliversSql("j")}} OR j.kind='heartbeat')
                JOIN runs r ON r.id=cr.run_id AND r.status IN ('succeeded','failed','cancelled')
                WHERE cr.delivery IS NULL)
            ORDER BY account.id
            $fn$;
        {{BackgroundWorkWatch.FunctionSql}}
        DO $definers$
        DECLARE definer regprocedure;
        BEGIN
            FOR definer IN SELECT p.oid::regprocedure FROM pg_proc p
                WHERE p.pronamespace = current_schema()::regnamespace AND p.prosecdef
                  AND p.proname IN ('harness_exec_capacity', 'harness_retirement_journal_owners',
                      'harness_reject_retired_attachment_identity', 'harness_owners_with_queued_runs',
                      'harness_owners_with_queued_exec_jobs', 'harness_owners_with_pending_wakes',
                      'harness_owners_with_memory_index_jobs', 'harness_background_work',
                      'harness_owners_with_remote_projects', 'harness_owners_with_due_upstream_work',
                      'harness_owners_with_undecided_cron_runs', 'harness_owners_with_cron_jobs',
                      'harness_owners_with_subagent_work', 'harness_owners_with_device_jobs',
                      'harness_owners_with_paused_runs', 'harness_owners_with_provider_wait_notices',
                      'harness_owners_with_wiki_passage_jobs', 'harness_owners_with_active_memory',
                      'harness_owners_with_enabled_esphome_voice', 'harness_owners_with_unsettled_esphome_voice')
            LOOP
                EXECUTE format('ALTER FUNCTION %s SET search_path = %I, pg_temp', definer, current_schema());
                EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC', definer);
            END LOOP;
        END $definers$;
        """;
}
