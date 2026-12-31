-- The first step after restoring a database (docs/setup.md#restoring-a-database, spec 20.2): run with application writes
-- stopped, with the migration role, after restoring and before starting Harness. Only for a rollback. An upgrade or a server
-- replacement never runs this, and valid sessions and registrations survive those. `harness restore` runs it by itself.
-- Calendar schedules are computed in the session's time zone: set it to the instance's (PGTZ).
--
-- A database cannot detect wholesale rollback from state rolled back with it, so the operator's run of this script is what
-- establishes it. Everything here assumes a row may already have had its effect after the backup was taken: nothing is replayed.
-- Run scripts/companion-restore-reset.sql with it. Running it again takes a newer epoch and cutoff, and changes nothing else.
BEGIN;

DO $restore_fence$ BEGIN
    IF row_security_active('runs') THEN
        RAISE EXCEPTION 'Run the restore fence as the migration role: row-level security would hide every owner''s rows from this one.';
    END IF;
END $restore_fence$;

UPDATE harness_instance SET restore_epoch = restore_epoch + 1, recovery_cutoff = clock_timestamp();

-- The fresh security epoch: every restored browser session and outstanding capability ends. A rotated stamp also voids any
-- reset token issued from the restored state. Account, role and recovery-address state itself is the operator's to reconcile:
-- a backup cannot reconstruct revocations made after it (the runbook lists what to check).
UPDATE user_sessions SET revoked_at = COALESCE(revoked_at, clock_timestamp());
UPDATE account_invitations SET revoked_at = clock_timestamp() WHERE consumed_at IS NULL AND revoked_at IS NULL;
DELETE FROM account_email_verifications;
UPDATE user_credentials SET security_stamp = replace(gen_random_uuid()::text, '-', '');
UPDATE users SET authorization_revision = authorization_revision + 1, concurrency_stamp = replace(gen_random_uuid()::text, '-', ''),
    updated_at = clock_timestamp();

-- A restored Ready row is not authority over a Pod. Startup reconciliation lists actual Pods, deletes any no row claims, and
-- proves each of these ended before admitting anything; an unprovable one stays quarantined.
UPDATE user_execution_runtimes SET state = 'unavailable', reason_code = 'database_restored', transition_deadline = NULL,
    revision = revision + 1, updated_at = clock_timestamp()
WHERE state <> 'stopped';

-- Effect-capable queues. A row that looks unclaimed may have run after the backup, so none runs now.
UPDATE tool_executions SET status = 'execution_failed',
        completed_at = GREATEST(clock_timestamp(), COALESCE(started_at, requested_at)),
        error = 'This database was restored from a backup; whether this tool ran is unknown. It was not repeated.',
        provider_result_content = CASE WHEN provider_turn_id IS NULL THEN provider_result_content
            ELSE jsonb_build_object('error', 'This database was restored from a backup; whether this tool ran is unknown. It was not repeated.')::text END
WHERE status IN ('pending', 'running');
-- Ending a run turns a message waiting behind it into the conversation's next queued run, by a trigger deferred to commit.
-- Fired here instead, each such turn ends like the others: its message stays in the conversation and does not run.
DO $restore_runs$ BEGIN
    SET CONSTRAINTS runs_promote_pending_steering IMMEDIATE;
    -- In a backup from before schema 66 an open question holds such messages until it is answered, and they would run then. So it goes first.
    IF EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'pending_user_questions'::regclass AND tgname = 'pending_user_questions_release_turn_queue') THEN
        SET CONSTRAINTS pending_user_questions_release_turn_queue IMMEDIATE;
        WITH cleared AS (
            DELETE FROM pending_user_questions question WHERE EXISTS (SELECT 1 FROM run_steering_requests waiting
                WHERE waiting.conversation_id = question.conversation_id AND waiting.delivery_status = 'pending' AND waiting.disposition = 'queued')
            RETURNING tool_execution_id)
        DELETE FROM user_notification_events event USING cleared WHERE event.question_execution_id = cleared.tool_execution_id;
    END IF;
    LOOP
        UPDATE runs SET status = 'failed', completed_at = GREATEST(clock_timestamp(), COALESCE(started_at, created_at)),
                error = 'This database was restored from a backup; whether this run went further is unknown. It was not repeated.'
        WHERE status IN ('queued', 'running');
        EXIT WHEN NOT FOUND;
    END LOOP;
END $restore_runs$;
UPDATE exec_jobs SET status = 'interrupted', completed_at = GREATEST(clock_timestamp(), COALESCE(started_at, created_at)),
        error = 'This database was restored from a backup; whether this command ran is unknown. It was not repeated.'
WHERE status IN ('queued', 'running');
UPDATE conversation_compactions SET status = 'failed', completed_at = clock_timestamp(),
        error = 'This database was restored from a backup; verbatim context was retained.'
WHERE status = 'pending';
-- Pending wakes and provider continuations belong to the autonomous epoch this ends.
UPDATE execution_scopes SET autonomous_epoch = autonomous_epoch + 1,
        provider_continuation_id = NULL, provider_continuation_fingerprint = NULL;
UPDATE mcp_elicitations SET status = 'cancelled', resolved_at = clock_timestamp() WHERE status = 'pending';
UPDATE device_action_confirmations SET status = 'cancelled', resolution = 'This database was restored from a backup.',
        resolved_at = clock_timestamp()
WHERE status = 'pending';
UPDATE companion_device_calls SET state = 'unknown', completed_at = clock_timestamp() WHERE state IN ('accepted', 'started');
DELETE FROM mcp_oauth_flows WHERE consumed_at IS NULL;
-- A queued push may already have gone out; the next change queues its own.
UPDATE project_pull_requests SET pending_commit = NULL, pending_rewritten = FALSE, next_push_at = NULL, lease_id = NULL, lease_expires_at = NULL,
        updated_at = clock_timestamp()
WHERE pending_commit IS NOT NULL OR lease_id IS NOT NULL;
-- A notification already sent would be sent twice; one lost is only a missed nudge, and its conversation still shows it.
UPDATE web_push_deliveries SET abandoned_at = clock_timestamp(), last_error = 'database_restored' WHERE delivered_at IS NULL AND abandoned_at IS NULL;
UPDATE user_notification_events SET published_at = clock_timestamp() WHERE published_at IS NULL;
UPDATE pending_user_questions SET reminded_at = GREATEST(clock_timestamp(), created_at) WHERE reminded_at IS NULL;

-- The deliberate missed-run decision for cron: every occurrence due before the cutoff is skipped, and a recurring job's next
-- occurrence keeps its phase, or its time of day on its chosen weekdays (bit 0 Monday, as CronSchedule). A one-shot that was
-- due may have fired after the backup, so it does not fire again: it moves a year out for its owner to retire or reschedule,
-- rather than disappearing.
UPDATE cron_jobs SET
        next_run_at = CASE WHEN one_shot THEN clock_timestamp() + interval '1 year'
            WHEN local_time IS NOT NULL THEN (
                SELECT min((day + local_time)::timestamptz) FROM (SELECT clock_timestamp()::date + ahead AS day FROM generate_series(0, 8) AS ahead) days
                WHERE weekdays & (1 << (extract(isodow FROM day)::int - 1)) <> 0 AND (day + local_time)::timestamptz > clock_timestamp())
            ELSE next_run_at + make_interval(secs => interval_seconds * (floor(extract(epoch FROM clock_timestamp() - next_run_at) / interval_seconds) + 1)) END,
        pending_due_at = NULL, revision = revision + 1, updated_at = clock_timestamp()
WHERE next_run_at <= clock_timestamp() OR pending_due_at IS NOT NULL;
-- An ended occurrence whose result had no delivery decision yet may have been delivered after the backup.
UPDATE cron_job_runs SET delivery = 'unavailable', delivered_at = clock_timestamp(),
        delivery_detail = 'This database was restored from a backup; whether this result was delivered is unknown. It was not sent again.'
FROM cron_jobs WHERE cron_jobs.id = cron_job_runs.cron_job_id AND delivery IS NULL
    -- Read this way because a backup from before heartbeats (schema 62) has no such column.
    AND (deliver_to_origin OR delivery_binding_id IS NOT NULL OR to_jsonb(cron_jobs)->>'kind' = 'heartbeat');

-- Channel delivery: unsent is failed, a send in progress is unknown. Ending every route and connection generation also
-- fences anything still queued, and makes later redelivery of a pre-cutoff or undated event fail provenance even when
-- its completion receipt was lost with the rollback (ChannelRouting.ProvenanceRefusal).
UPDATE channel_outbox SET status = 'indeterminate', lease_until = NULL, dispatched_at = COALESCE(dispatched_at, clock_timestamp()),
        last_error = 'This database was restored from a backup; delivery is unknown.', updated_at = clock_timestamp()
WHERE status = 'sending';
UPDATE channel_delivery_attempts SET outcome = 'indeterminate', completed_at = clock_timestamp(),
        error = 'This database was restored from a backup; delivery is unknown.'
WHERE outcome = 'sending';
UPDATE channel_outbox SET status = 'failed', presentation_pending = FALSE, lease_until = NULL,
        last_error = 'This database was restored from a backup; this reply was not sent.', updated_at = clock_timestamp()
WHERE status = 'queued';
UPDATE channel_voice_outbox SET status = 'skipped', lease_until = NULL, completed_at = clock_timestamp(),
        last_error = 'This database was restored from a backup; this reply was not played.', updated_at = clock_timestamp()
WHERE status = 'queued';
UPDATE channel_voice_outbox SET status = CASE WHEN first_audio_at IS NULL THEN 'skipped' ELSE 'indeterminate' END, lease_until = NULL,
        last_error = 'This database was restored from a backup; playback is unknown.', updated_at = clock_timestamp()
WHERE status = 'playing';
UPDATE channel_inbound_events SET status = 'failed', lease_until = NULL, updated_at = clock_timestamp(),
        error = 'This database was restored from a backup; this message was not processed.'
WHERE status IN ('received', 'processing');
UPDATE channel_message_mutations SET status = 'failed', updated_at = clock_timestamp(),
        error = 'This database was restored from a backup; this change was not applied.'
WHERE status = 'received';
-- A route's generation is only ever ended by its trigger, on a change like this one. Twice leaves each binding as it was,
-- with a generation that started now. A suspended binding may not be enabled even for an instant (its check constraint),
-- and needs no change: only its owner's re-enabling reopens it, and that starts a new generation.
UPDATE channel_bindings SET enabled = NOT enabled WHERE suspended_reason IS NULL;
UPDATE channel_bindings SET enabled = NOT enabled WHERE suspended_reason IS NULL;
UPDATE channel_accounts SET connection_generation = connection_generation + 1 WHERE retired_at IS NULL;

INSERT INTO account_audit_events (actor_user_id, action, target_user_id, resource_class, outcome, metadata)
SELECT NULL, 'instance.restore_fence', NULL, 'instance', 'applied',
    jsonb_build_object('restoreEpoch', restore_epoch, 'recoveryCutoff', recovery_cutoff) FROM harness_instance;

COMMIT;
