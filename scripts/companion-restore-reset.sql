-- The second step of the database restore runbook (docs/setup.md#restoring-a-database): run it with
-- application writes stopped, after restoring and before starting Harness. A database cannot detect
-- wholesale rollback using only state rolled back with it, so a restored registration is trusted
-- again only through fresh enrollment. Revoked rows stay as tombstones. Idempotent.
BEGIN;
-- Every owner's devices, so the migration role only: row-level security would turn this into a silent no-op for any other.
DO $restore_reset$ BEGIN
    IF row_security_active('companion_devices') THEN
        RAISE EXCEPTION 'Run the companion reset as the migration role: row-level security would hide every owner''s devices from this one.';
    END IF;
END $restore_reset$;
UPDATE companion_devices
SET state = 'revoked', revoked_at = COALESCE(revoked_at, clock_timestamp()), session_generation = NULL
WHERE state <> 'revoked';
UPDATE companion_enrollments
SET state = 'revoked', secret_hash = NULL
WHERE state <> 'completed';
DELETE FROM companion_renewal_challenges;
UPDATE companion_issuances
SET state = 'failed', failure = 'registration_removed', completed_at = clock_timestamp()
WHERE state = 'pending';
COMMIT;
