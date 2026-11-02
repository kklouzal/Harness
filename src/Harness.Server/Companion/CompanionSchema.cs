// Additive device schema (docs/companion.md#persistent-records). Revoked rows are tombstones: they
// are never deleted while the owner exists, so an unknown or revoked UUID can never come back merely
// because a CA-signed certificate is presented.
internal static class CompanionSchema
{
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS companion_instances (
            owner_user_id uuid PRIMARY KEY REFERENCES users (id) ON DELETE CASCADE,
            instance_id uuid NOT NULL UNIQUE,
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
        ALTER TABLE cron_jobs ADD COLUMN IF NOT EXISTS node_id uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS default_node_id uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS node_scope text CHECK (char_length(node_scope) <= 32);
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS device_id uuid;
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS device_job_id text CHECK (char_length(device_job_id) <= 128);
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
        """;
}
