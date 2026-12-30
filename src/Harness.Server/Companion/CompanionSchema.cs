// The device schema (docs/companion.md#persistent-records). Revoked rows are tombstones: they are
// never deleted while the owner exists, so an unknown or revoked UUID can never come back merely
// because a CA-signed certificate is presented.
internal static class CompanionSchema
{
    internal const string SchemaSql = """
        -- The Harness instance's companion state, one row whoever configured it: its hostnames and trust
        -- state outlive every account (multi-user specification 15.1). Its UUID is harness_instance's.
        CREATE TABLE IF NOT EXISTS companion_instances (
            singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
            managed_hostname text CHECK (char_length(managed_hostname) BETWEEN 1 AND 253),
            companion_hostname text CHECK (char_length(companion_hostname) BETWEEN 1 AND 253),
            companion_previous_hostname text CHECK (char_length(companion_previous_hostname) BETWEEN 1 AND 253),
            companion_hostname_changed_at timestamptz,
            trust_generation integer NOT NULL DEFAULT 1 CHECK (trust_generation BETWEEN 1 AND 9),
            transition_phase text NOT NULL DEFAULT 'stable'
                CHECK (transition_phase IN ('stable', 'staging', 'cutover', 'cleanup', 'blocked')),
            transition_generation integer CHECK (transition_generation BETWEEN 2 AND 9),
            transition_started_at timestamptz,
            transition_cutover_at timestamptz,
            transition_failure text CHECK (char_length(transition_failure) <= 2000),
            cutover_attempt_started_at timestamptz,
            cutover_web_revision bigint,
            cutover_companion_revision bigint,
            cutover_retry_at timestamptz,
            trust_document text CHECK (octet_length(trust_document) <= 1048576),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );


        CREATE TABLE IF NOT EXISTS companion_devices (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            state text NOT NULL CHECK (state IN ('pending', 'active', 'revoked')),
            hostname text CHECK (char_length(hostname) BETWEEN 1 AND 255),
            platform text CHECK (char_length(platform) BETWEEN 1 AND 32),
            os_version text CHECK (char_length(os_version) <= 128),
            architecture text CHECK (char_length(architecture) BETWEEN 1 AND 32),
            version text CHECK (char_length(version) <= 128),
            public_key_spki bytea CHECK (octet_length(public_key_spki) <= 256),
            spki_sha256 bytea CHECK (octet_length(spki_sha256) = 32),
            key_id text CHECK (char_length(key_id) <= 64),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            registered_at timestamptz,
            last_seen_at timestamptz,
            revoked_at timestamptz,
            credential_serial text CHECK (char_length(credential_serial) <= 128),
            credential_not_after timestamptz,
            credential_generation integer,
            trust_generation_ack integer,
            successor_root_ack integer,
            successor_credential_ack integer,
            trust_error text CHECK (char_length(trust_error) <= 2000),
            server_cert_serial text CHECK (char_length(server_cert_serial) <= 128),
            server_cert_not_after timestamptz,
            companion_url_ack text CHECK (char_length(companion_url_ack) <= 300),
            companion_url_error text CHECK (char_length(companion_url_error) <= 2000),
            update_state text CHECK (char_length(update_state) <= 64),
            update_version text CHECK (char_length(update_version) <= 128),
            update_error text CHECK (char_length(update_error) <= 2000),
            agent_stopped boolean NOT NULL DEFAULT FALSE,
            session_generation bigint,
            capability_summary jsonb,
            UNIQUE (id, owner_user_id),
            CHECK (state <> 'active' OR (public_key_spki IS NOT NULL AND spki_sha256 IS NOT NULL AND registered_at IS NOT NULL)),
            CHECK (state <> 'revoked' OR revoked_at IS NOT NULL)
        );
        CREATE INDEX IF NOT EXISTS companion_devices_owner_state_idx
            ON companion_devices (owner_user_id, state, registered_at, id);

        CREATE TABLE IF NOT EXISTS companion_enrollments (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            device_id uuid NOT NULL,
            platform text NOT NULL CHECK (char_length(platform) BETWEEN 1 AND 32),
            architecture text NOT NULL CHECK (char_length(architecture) BETWEEN 1 AND 32),
            delivery text NOT NULL CHECK (delivery IN ('installer', 'registration')),
            state text NOT NULL CHECK (state IN ('pending', 'redeeming', 'completed', 'expired', 'revoked')),
            secret_hash bytea CHECK (octet_length(secret_hash) = 32),
            expires_at timestamptz NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            setup_sha256 text CHECK (char_length(setup_sha256) = 64),
            setup_file_name text CHECK (char_length(setup_file_name) <= 200),
            setup_downloaded_at timestamptz,
            bound_spki_sha256 bytea CHECK (octet_length(bound_spki_sha256) = 32),
            bound_csr_sha256 bytea CHECK (octet_length(bound_csr_sha256) = 32),
            operation_id uuid UNIQUE,
            bound_at timestamptz,
            FOREIGN KEY (device_id, owner_user_id)
                REFERENCES companion_devices (id, owner_user_id) ON DELETE CASCADE,
            CHECK ((operation_id IS NULL) = (bound_spki_sha256 IS NULL)),
            CHECK ((operation_id IS NULL) = (bound_csr_sha256 IS NULL))
        );
        CREATE INDEX IF NOT EXISTS companion_enrollments_device_idx ON companion_enrollments (device_id);
        CREATE INDEX IF NOT EXISTS companion_enrollments_owner_state_idx
            ON companion_enrollments (owner_user_id, state, expires_at, id);

        CREATE TABLE IF NOT EXISTS companion_issuances (
            operation_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            device_id uuid NOT NULL,
            kind text NOT NULL CHECK (kind IN ('enrollment', 'renewal')),
            state text NOT NULL CHECK (state IN ('pending', 'issued', 'failed')),
            csr_der bytea NOT NULL CHECK (octet_length(csr_der) <= 4096),
            csr_sha256 bytea NOT NULL CHECK (octet_length(csr_sha256) = 32),
            public_key_spki bytea NOT NULL CHECK (octet_length(public_key_spki) <= 256),
            spki_sha256 bytea NOT NULL CHECK (octet_length(spki_sha256) = 32),
            issuer_generation integer NOT NULL CHECK (issuer_generation BETWEEN 1 AND 9),
            request_name text NOT NULL CHECK (char_length(request_name) <= 253),
            serial text CHECK (char_length(serial) <= 128),
            chain_pem text CHECK (octet_length(chain_pem) <= 65536),
            issuer_key_id text CHECK (char_length(issuer_key_id) <= 128),
            not_before timestamptz,
            not_after timestamptz,
            failure text CHECK (char_length(failure) <= 2000),
            request_deleted_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamptz,
            FOREIGN KEY (device_id, owner_user_id)
                REFERENCES companion_devices (id, owner_user_id) ON DELETE CASCADE,
            CHECK (state <> 'issued' OR (serial IS NOT NULL AND chain_pem IS NOT NULL AND not_after IS NOT NULL)),
            UNIQUE (device_id, serial)
        );
        CREATE INDEX IF NOT EXISTS companion_issuances_device_created_idx
            ON companion_issuances (device_id, created_at);
        CREATE INDEX IF NOT EXISTS companion_issuances_undeleted_requests_idx
            ON companion_issuances (completed_at, operation_id)
            WHERE state <> 'pending' AND request_deleted_at IS NULL;

        CREATE TABLE IF NOT EXISTS companion_renewal_challenges (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            device_id uuid NOT NULL,
            operation_id uuid NOT NULL,
            nonce bytea NOT NULL CHECK (octet_length(nonce) = 32),
            csr_sha256 bytea NOT NULL CHECK (octet_length(csr_sha256) = 32),
            spki_sha256 bytea NOT NULL CHECK (octet_length(spki_sha256) = 32),
            audience text NOT NULL CHECK (char_length(audience) <= 300),
            expires_at timestamptz NOT NULL,
            consumed_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (device_id, owner_user_id)
                REFERENCES companion_devices (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS companion_renewal_challenges_device_idx
            ON companion_renewal_challenges (device_id, expires_at);

        -- Node selection (companion specification section 4.2). Null means Harness; values keep
        -- referencing the device row when it is revoked. Node routing uses these columns.
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS default_node_id uuid;
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS node_id uuid;
        -- True keeps tools on node_id; false makes it only the default. Existing bindings stay restricted.
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS node_restricted boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE cron_jobs ADD COLUMN IF NOT EXISTS node_id uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS default_node_id uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS node_scope text CHECK (char_length(node_scope) <= 32);
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS device_id uuid;
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS device_job_id text CHECK (char_length(device_job_id) <= 128);
        -- Set on an interactive device session, the same device_id and device_job_id pair (4.2).
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS pty_rows integer CHECK (pty_rows BETWEEN 1 AND 500);
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS pty_columns integer CHECK (pty_columns BETWEEN 1 AND 500);
        DO $companion_nodes$
        DECLARE
            selection record;
        BEGIN
            FOR selection IN SELECT * FROM (VALUES
                ('conversations', 'default_node_id', 'conversations_default_node_fkey'),
                ('channel_bindings', 'node_id', 'channel_bindings_node_fkey'),
                ('cron_jobs', 'node_id', 'cron_jobs_node_fkey'),
                ('runs', 'default_node_id', 'runs_default_node_fkey'),
                ('exec_jobs', 'device_id', 'exec_jobs_device_fkey')) AS item(table_name, column_name, constraint_name)
            LOOP
                IF NOT EXISTS (SELECT 1 FROM pg_constraint
                    WHERE conrelid = selection.table_name::regclass AND conname = selection.constraint_name) THEN
                    EXECUTE format(
                        'ALTER TABLE %I ADD CONSTRAINT %I FOREIGN KEY (%I, owner_user_id) REFERENCES companion_devices (id, owner_user_id)',
                        selection.table_name, selection.constraint_name, selection.column_name);
                END IF;
            END LOOP;
        END
        $companion_nodes$;

        CREATE TABLE IF NOT EXISTS conversation_node_state (
            conversation_id uuid NOT NULL,
            device_id uuid NOT NULL,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            working_directory text NOT NULL CHECK (char_length(working_directory) BETWEEN 1 AND 4096),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (conversation_id, device_id),
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (device_id, owner_user_id)
                REFERENCES companion_devices (id, owner_user_id)
        );
        CREATE INDEX IF NOT EXISTS conversation_node_state_device_idx ON conversation_node_state (device_id);

        -- Device protections (docs/design/device-protections.md). The folders where deletes on a device run without
        -- asking. Every change advances approved_folders_revision, 0 until the list is first written: the defaults are
        -- written only then, when the device first reports its home and OS, so folders the owner removes stay removed, and
        -- an owner's edit names the revision it read.
        ALTER TABLE companion_devices ADD COLUMN IF NOT EXISTS approved_folders_revision bigint NOT NULL DEFAULT 0
            CHECK (approved_folders_revision >= 0);
        CREATE TABLE IF NOT EXISTS device_approved_folders (
            device_id uuid NOT NULL,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            path text NOT NULL CHECK (char_length(path) BETWEEN 2 AND 1024),
            created_by text NOT NULL CHECK (created_by IN ('default', 'user', 'confirmation')),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (device_id, path),
            FOREIGN KEY (device_id, owner_user_id)
                REFERENCES companion_devices (id, owner_user_id) ON DELETE CASCADE
        );

        -- One device call waiting for the owner's confirmation (DeviceConfirmationService), mirroring mcp_elicitations.
        -- An answer of this conversation (approved_conversation) is also its grant: later deletes on the same device
        -- inside granted_folders run without asking until the conversation ends.
        CREATE TABLE IF NOT EXISTS device_action_confirmations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            run_id uuid NOT NULL,
            tool_execution_id uuid NOT NULL,
            device_id uuid NOT NULL,
            node text NOT NULL CHECK (char_length(node) BETWEEN 1 AND 300),
            tool_name text NOT NULL CHECK (char_length(tool_name) BETWEEN 1 AND 64),
            summary text NOT NULL CHECK (char_length(summary) BETWEEN 1 AND 2000),
            findings jsonb NOT NULL CHECK (jsonb_typeof(findings) = 'array' AND octet_length(findings::text) <= 65536),
            once_only boolean NOT NULL,
            status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'approved_once', 'approved_conversation',
                'approved_folder', 'declined', 'expired', 'cancelled')),
            granted_folders text[] CHECK (cardinality(granted_folders) BETWEEN 1 AND 64),
            answered_by text CHECK (answered_by IN ('web', 'channel')),
            resolution text CHECK (char_length(resolution) BETWEEN 1 AND 500),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            expires_at timestamptz NOT NULL,
            resolved_at timestamptz,
            CHECK ((status = 'pending') = (resolved_at IS NULL)),
            CHECK ((status IN ('approved_once', 'approved_conversation', 'approved_folder', 'declined')) = (answered_by IS NOT NULL)),
            CHECK ((status IN ('approved_conversation', 'approved_folder')) = (granted_folders IS NOT NULL)),
            CHECK (NOT once_only OR status NOT IN ('approved_conversation', 'approved_folder')),
            FOREIGN KEY (run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            FOREIGN KEY (device_id, owner_user_id) REFERENCES companion_devices (id, owner_user_id)
        );
        CREATE INDEX IF NOT EXISTS device_action_confirmations_pending_idx
            ON device_action_confirmations (conversation_id) WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS device_action_confirmations_run_idx ON device_action_confirmations (run_id);
        CREATE INDEX IF NOT EXISTS device_action_confirmations_grants_idx
            ON device_action_confirmations (conversation_id, device_id) WHERE status = 'approved_conversation';
        -- A waiting confirmation needs the owner's attention: its needs_input notification (UserNotifications) names it, and
        -- carries no run, so it never takes the place of the run's own notification. It goes with the confirmation.
        ALTER TABLE user_notification_events ADD COLUMN IF NOT EXISTS device_confirmation_id uuid
            REFERENCES device_action_confirmations (id) ON DELETE CASCADE;
        CREATE INDEX IF NOT EXISTS user_notification_events_device_confirmation_idx
            ON user_notification_events (device_confirmation_id) WHERE device_confirmation_id IS NOT NULL;

        -- Durable duplicate suppression on the Harness side of a device call (specification 13.3):
        -- the row commits before the frame is sent, so a journal failure sends nothing, and a repeated
        -- ID with a changed request is a conflict rather than a second effect.
        CREATE TABLE IF NOT EXISTS companion_device_calls (
            call_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            device_id uuid NOT NULL,
            run_id uuid,
            tool_execution_id uuid,
            method text NOT NULL CHECK (char_length(method) <= 64),
            request_sha256 bytea NOT NULL CHECK (octet_length(request_sha256) = 32),
            state text NOT NULL CHECK (state IN ('accepted', 'started', 'completed', 'error', 'cancelled', 'unknown')),
            admission_expires_at timestamptz NOT NULL,
            result jsonb,
            error_code text CHECK (char_length(error_code) <= 64),
            device_job_id text CHECK (char_length(device_job_id) <= 128),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamptz,
            FOREIGN KEY (device_id, owner_user_id) REFERENCES companion_devices (id, owner_user_id)
        );
        CREATE INDEX IF NOT EXISTS companion_device_calls_open_idx
            ON companion_device_calls (device_id, created_at) WHERE state IN ('accepted', 'started');
        CREATE INDEX IF NOT EXISTS companion_device_calls_retention_idx ON companion_device_calls (created_at);

        -- Device captures under a conversation's root, which expire with their previews (16.4).
        CREATE TABLE IF NOT EXISTS companion_device_outputs (
            tool_execution_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            expired_at timestamptz
        );
        CREATE INDEX IF NOT EXISTS companion_device_outputs_due_idx
            ON companion_device_outputs (created_at) WHERE expired_at IS NULL;

        -- What a conversation's snapshot reads for its running run's interactive device sessions.
        CREATE INDEX IF NOT EXISTS exec_jobs_device_terminals_idx ON exec_jobs (originating_run_id) WHERE pty_rows IS NOT NULL;

        -- What the device job supervisor scans every two seconds.
        CREATE INDEX IF NOT EXISTS exec_jobs_running_on_device_idx ON exec_jobs (device_id) WHERE device_id IS NOT NULL AND status = 'running';


        -- The only paths to these tables with no owner set (multi-user specification 8.2). A machine route
        -- has no owner until it finds the registration its proof must match, and instance maintenance must
        -- consider every owner's devices. So each returns an account ID or a count, never a device's details,
        -- and everything else then happens in that owner's transaction.
        CREATE OR REPLACE FUNCTION harness_companion_device_owner(p_device uuid) RETURNS uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$ SELECT owner_user_id FROM companion_devices WHERE id = p_device $fn$;
        CREATE OR REPLACE FUNCTION harness_companion_registered_device_count() RETURNS integer
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$ SELECT count(*)::integer FROM companion_devices WHERE state <> 'pending' $fn$;
        CREATE OR REPLACE FUNCTION harness_companion_unacknowledged_url_device_count(p_url text) RETURNS integer
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$ SELECT count(*)::integer FROM companion_devices WHERE state = 'active' AND companion_url_ack IS DISTINCT FROM p_url $fn$;
        CREATE OR REPLACE FUNCTION harness_companion_stale_certificate_device_count(p_not_after timestamptz) RETURNS integer
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT count(*)::integer FROM companion_devices
            WHERE state = 'active' AND session_generation IS NOT NULL
              AND last_seen_at > now() - interval '5 minutes'
              AND server_cert_not_after < p_not_after - interval '1 second'
            $fn$;
        CREATE OR REPLACE FUNCTION harness_companion_owners_with_url_errors() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$ SELECT DISTINCT owner_user_id FROM companion_devices WHERE companion_url_error IS NOT NULL $fn$;
        CREATE OR REPLACE FUNCTION harness_companion_owners_due_for_maintenance(
            p_now timestamptz, p_prune_before timestamptz, p_limit integer) RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT owner_user_id FROM companion_enrollments
            WHERE state = 'pending' AND operation_id IS NULL AND expires_at <= p_now
            UNION
            SELECT owner_user_id FROM companion_renewal_challenges WHERE expires_at <= p_now
            UNION
            SELECT owner_user_id FROM companion_issuances
            WHERE state <> 'pending' AND (request_deleted_at IS NULL OR COALESCE(not_after, completed_at) < p_prune_before)
            ORDER BY owner_user_id LIMIT p_limit
            $fn$;
        -- Pinned to the schema migrating them, which is public in every deployment; only the serving role's
        -- explicit grant may call them.
        DO $companion_definer_functions$
        DECLARE
            definer regprocedure;
        BEGIN
            FOR definer IN SELECT p.oid::regprocedure FROM pg_proc p
                WHERE p.pronamespace = current_schema()::regnamespace AND p.prosecdef AND p.proname LIKE 'harness\_companion\_%'
            LOOP
                EXECUTE format('ALTER FUNCTION %s SET search_path = %I, pg_temp', definer, current_schema());
                EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC', definer);
            END LOOP;
        END
        $companion_definer_functions$;

        -- A run's default node and what it may name (specification 17.2), resolved once at claim.
        -- The first matching row of the table wins. plpgsql so the tables it reads may be created by
        -- schemas applied after this one.
        CREATE OR REPLACE FUNCTION harness_node_selection(p_owner uuid, p_conversation uuid)
            RETURNS TABLE (node_id uuid, scope text) LANGUAGE plpgsql STABLE AS $body$
        DECLARE
            selected uuid;
            selected_scope text;
            restricted boolean;
            in_project boolean;
        BEGIN
            SELECT parent.default_node_id, parent.node_scope INTO selected, selected_scope
            FROM subagent_tasks task JOIN runs parent ON parent.id = task.parent_run_id
            WHERE task.child_conversation_id = p_conversation AND task.owner_user_id = p_owner
            ORDER BY task.created_at DESC, task.id DESC LIMIT 1;
            IF FOUND THEN
                node_id := selected;
                scope := COALESCE(selected_scope, 'any_device');
                RETURN NEXT;
                RETURN;
            END IF;
            -- A coding conversation takes its device from the same place as a chat; its scope keeps a command that names no
            -- node in the worktree on Harness (NodeScopes.Project).
            in_project := EXISTS (SELECT 1 FROM coding_conversations coding WHERE coding.conversation_id = p_conversation);
            SELECT b.node_id, b.node_restricted INTO selected, restricted FROM channel_bindings b
            WHERE b.conversation_id = p_conversation AND b.owner_user_id = p_owner;
            IF NOT FOUND THEN
                SELECT b.node_id, b.node_restricted INTO selected, restricted FROM channel_binding_subconversations sc
                JOIN channel_bindings b ON b.id = sc.binding_id AND b.owner_user_id = sc.owner_user_id
                WHERE sc.conversation_id = p_conversation AND sc.owner_user_id = p_owner;
            END IF;
            IF FOUND THEN
                node_id := selected;
                scope := CASE WHEN in_project THEN CASE WHEN restricted THEN 'project_fixed' ELSE 'project' END
                    WHEN restricted THEN 'fixed' ELSE 'any_device' END;
                RETURN NEXT;
                RETURN;
            END IF;
            SELECT j.node_id INTO selected FROM cron_jobs j
            WHERE j.conversation_id = p_conversation AND j.owner_user_id = p_owner;
            IF FOUND THEN
                node_id := selected;
                scope := 'fixed';
                RETURN NEXT;
                RETURN;
            END IF;
            SELECT c.default_node_id INTO selected FROM conversations c
            WHERE c.id = p_conversation AND c.owner_user_id = p_owner;
            node_id := selected;
            scope := CASE WHEN in_project THEN 'project' ELSE 'any_device' END;
            RETURN NEXT;
        END
        $body$;
        """;

    /// <summary>
    /// Schema 64. A subagent's device confirmation is asked in the conversation of the main agent it works for:
    /// conversation_id is where it is asked and its grant counts, run_conversation_id the conversation of the run that asks.
    /// And a channel binding's node settings count in its coding conversations too. Before, those could use any device
    /// whatever the binding said, and its form did not show the setting, so the existing bindings of a project keep that:
    /// they are no longer restricted. Once, at the upgrade: later the owner's choice stands.
    /// </summary>
    internal const string TeamAndProjectDevicesSql = """
        ALTER TABLE device_action_confirmations ADD COLUMN IF NOT EXISTS run_conversation_id uuid;
        DO $team_confirmations$
        DECLARE
            run_key name;
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'device_action_confirmations'::regclass
                AND conname = 'device_action_confirmations_run_fkey') THEN RETURN; END IF;
            UPDATE device_action_confirmations SET run_conversation_id = conversation_id;
            SELECT conname INTO STRICT run_key FROM pg_constraint
            WHERE conrelid = 'device_action_confirmations'::regclass AND contype = 'f' AND confrelid = 'runs'::regclass;
            EXECUTE format('ALTER TABLE device_action_confirmations DROP CONSTRAINT %I', run_key);
            ALTER TABLE device_action_confirmations
                ALTER COLUMN run_conversation_id SET NOT NULL,
                ADD CONSTRAINT device_action_confirmations_run_fkey FOREIGN KEY (run_id, owner_user_id, run_conversation_id)
                    REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
                ADD CONSTRAINT device_action_confirmations_conversation_fkey FOREIGN KEY (conversation_id, owner_user_id)
                    REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE;
        END $team_confirmations$;
        CREATE INDEX IF NOT EXISTS device_action_confirmations_conversation_idx ON device_action_confirmations (conversation_id);
        DO $project_binding_nodes$ BEGIN
            IF to_regclass(format('%I.harness_schema_version', current_schema())) IS NULL THEN RETURN; END IF;
            IF (SELECT version FROM harness_schema_version) >= 64 THEN RETURN; END IF;
            UPDATE channel_bindings SET node_restricted = FALSE WHERE project_id IS NOT NULL AND node_restricted;
        END $project_binding_nodes$;
        """;
}
