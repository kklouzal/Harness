using Npgsql;

/// <summary>
/// Account, session, invitation and audit tables, applied by the one schema authority. The credential
/// table is separate from <c>users</c> so that ordinary account reads cannot select a hash or stamp.
/// </summary>
internal static class AccountSchema
{
    internal const string Sql = """
        CREATE TABLE IF NOT EXISTS harness_instance (
            singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
            instance_id uuid NOT NULL,
            restore_epoch bigint NOT NULL DEFAULT 0 CHECK (restore_epoch >= 0),
            recovery_cutoff timestamp with time zone,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        INSERT INTO harness_instance (singleton, instance_id) VALUES (TRUE, gen_random_uuid())
        ON CONFLICT (singleton) DO NOTHING;

        ALTER TABLE users ADD COLUMN IF NOT EXISTS username text;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS normalized_username text;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS role text;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS state text;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS authorization_revision bigint NOT NULL DEFAULT 1;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS recovery_email text;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS normalized_recovery_email text;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS recovery_email_confirmed boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS concurrency_stamp text;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS origin text;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS created_at timestamp with time zone;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS updated_at timestamp with time zone;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS activated_at timestamp with time zone;
        ALTER TABLE users ADD COLUMN IF NOT EXISTS network_allowlist cidr[] NOT NULL DEFAULT '{}';

        -- A row from before accounts existed is established data awaiting operator bootstrap, never
        -- an invitable empty account. Its username is a placeholder until bootstrap names it.
        UPDATE users SET
            username = COALESCE(username, 'owner-' || substr(replace(id::text, '-', ''), 1, 12)),
            normalized_username = COALESCE(normalized_username, 'owner-' || substr(replace(id::text, '-', ''), 1, 12)),
            role = COALESCE(role, 'Administrator'),
            state = COALESCE(state, 'pending'),
            concurrency_stamp = COALESCE(concurrency_stamp, replace(gen_random_uuid()::text, '-', '')),
            origin = COALESCE(origin, 'bootstrap'),
            created_at = COALESCE(created_at, clock_timestamp()),
            updated_at = COALESCE(updated_at, clock_timestamp())
        WHERE username IS NULL OR normalized_username IS NULL OR role IS NULL OR state IS NULL
           OR concurrency_stamp IS NULL OR origin IS NULL OR created_at IS NULL OR updated_at IS NULL;

        ALTER TABLE users ALTER COLUMN username SET NOT NULL;
        ALTER TABLE users ALTER COLUMN normalized_username SET NOT NULL;
        ALTER TABLE users ALTER COLUMN role SET NOT NULL;
        ALTER TABLE users ALTER COLUMN state SET NOT NULL;
        ALTER TABLE users ALTER COLUMN concurrency_stamp SET NOT NULL;
        ALTER TABLE users ALTER COLUMN origin SET NOT NULL;
        ALTER TABLE users ALTER COLUMN created_at SET NOT NULL;
        ALTER TABLE users ALTER COLUMN created_at SET DEFAULT clock_timestamp();
        ALTER TABLE users ALTER COLUMN updated_at SET NOT NULL;
        ALTER TABLE users ALTER COLUMN updated_at SET DEFAULT clock_timestamp();
        ALTER TABLE users DROP COLUMN IF EXISTS trusted_lan_identity_key;

        -- Never part of this schema path, but found installed by hand on a long-lived database: it filled a missing
        -- message owner from the conversation. Every writer names the owner, and a schema must not depend on history.
        DO $legacy_owner$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'harness_set_message_owner_user_id'
                    AND pronamespace = current_schema()::regnamespace) THEN
                DROP TRIGGER IF EXISTS messages_set_owner_user_id ON messages;
                DROP FUNCTION harness_set_message_owner_user_id();
            END IF;
        END $legacy_owner$;

        DO $account$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'users_role_check' AND conrelid = 'users'::regclass) THEN
                ALTER TABLE users ADD CONSTRAINT users_role_check CHECK (role IN ('User', 'Administrator'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'users_state_check' AND conrelid = 'users'::regclass) THEN
                ALTER TABLE users ADD CONSTRAINT users_state_check CHECK (state IN ('pending', 'active', 'disabled', 'deleting'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'users_origin_check' AND conrelid = 'users'::regclass) THEN
                ALTER TABLE users ADD CONSTRAINT users_origin_check CHECK (origin IN ('bootstrap', 'invited'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'users_username_shape_check' AND conrelid = 'users'::regclass) THEN
                ALTER TABLE users ADD CONSTRAINT users_username_shape_check
                    CHECK (normalized_username ~ '^[a-z0-9._-]{3,64}$' AND normalized_username = lower(username));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'users_normalized_username_key' AND conrelid = 'users'::regclass) THEN
                ALTER TABLE users ADD CONSTRAINT users_normalized_username_key UNIQUE (normalized_username);
            END IF;
        END $account$;

        CREATE TABLE IF NOT EXISTS user_credentials (
            user_id uuid PRIMARY KEY REFERENCES users (id) ON DELETE CASCADE,
            password_hash text,
            security_stamp text NOT NULL,
            access_failed_count integer NOT NULL DEFAULT 0 CHECK (access_failed_count >= 0),
            lockout_end timestamp with time zone
        );
        INSERT INTO user_credentials (user_id, security_stamp)
        SELECT id, replace(gen_random_uuid()::text, '-', '') FROM users
        ON CONFLICT (user_id) DO NOTHING;

        CREATE TABLE IF NOT EXISTS user_sessions (
            id uuid PRIMARY KEY,
            key_hash bytea NOT NULL UNIQUE,
            user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            ticket bytea NOT NULL,
            security_stamp text NOT NULL,
            authorization_revision bigint NOT NULL,
            created_at timestamp with time zone NOT NULL,
            absolute_expires_at timestamp with time zone NOT NULL,
            last_interactive_at timestamp with time zone NOT NULL,
            last_authenticated_at timestamp with time zone NOT NULL,
            revoked_at timestamp with time zone,
            client_label text CHECK (client_label IS NULL OR length(client_label) <= 128)
        );
        CREATE INDEX IF NOT EXISTS user_sessions_user_idx ON user_sessions (user_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS user_sessions_expiry_idx ON user_sessions (absolute_expires_at);

        CREATE TABLE IF NOT EXISTS account_invitations (
            id uuid PRIMARY KEY,
            user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            secret_hash bytea NOT NULL UNIQUE,
            purpose text NOT NULL CHECK (purpose IN ('invitation', 'bootstrap', 'operator_recovery')),
            issued_by uuid,
            expires_at timestamp with time zone NOT NULL,
            consumed_at timestamp with time zone,
            revoked_at timestamp with time zone,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS account_invitations_one_open_idx
            ON account_invitations (user_id) WHERE consumed_at IS NULL AND revoked_at IS NULL;

        CREATE TABLE IF NOT EXISTS password_reset_consumptions (
            token_hash bytea PRIMARY KEY,
            user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            consumed_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );

        CREATE TABLE IF NOT EXISTS account_email_verifications (
            token_hash bytea PRIMARY KEY,
            user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            normalized_email text NOT NULL,
            expires_at timestamp with time zone NOT NULL,
            consumed_at timestamp with time zone
        );

        -- No foreign keys: audit rows outlive the accounts they describe, as redacted tombstones.
        CREATE TABLE IF NOT EXISTS account_audit_events (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            actor_user_id uuid,
            action text NOT NULL,
            target_user_id uuid,
            resource_class text,
            outcome text NOT NULL,
            metadata jsonb NOT NULL DEFAULT '{}'
        );
        CREATE INDEX IF NOT EXISTS account_audit_events_at_idx ON account_audit_events (at DESC);

        -- What a disablement or deletion still owes, and for a deleted account the redacted tombstone (spec 5.4, 16.3).
        -- No foreign key: the row outlives the account. It holds identifiers, timestamps and bounded codes, nothing else.
        CREATE TABLE IF NOT EXISTS account_lifecycle_settlements (
            user_id uuid PRIMARY KEY,
            kind text NOT NULL CHECK (kind IN ('disable', 'delete')),
            phase text NOT NULL CHECK (phase IN ('settling', 'settled', 'purging', 'files', 'completed')),
            requested_by uuid,
            requested_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            settled_at timestamp with time zone,
            completed_at timestamp with time zone,
            retry_at timestamp with time zone,
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            blocker text CHECK (blocker IS NULL OR char_length(blocker) <= 64),
            unresolved_retirements integer NOT NULL DEFAULT 0 CHECK (unresolved_retirements >= 0),
            CHECK ((phase = 'completed') = (completed_at IS NOT NULL) AND (phase <> 'completed' OR kind = 'delete'))
        );
        CREATE INDEX IF NOT EXISTS account_lifecycle_settlements_open_idx
            ON account_lifecycle_settlements (requested_at, user_id) WHERE phase <> 'completed';

        CREATE TABLE IF NOT EXISTS data_protection_keys (
            friendly_name text PRIMARY KEY,
            xml text NOT NULL,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );

        CREATE TABLE IF NOT EXISTS account_mail_settings (
            singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
            host text NOT NULL,
            port integer NOT NULL CHECK (port BETWEEN 1 AND 65535),
            username text,
            protected_password bytea,
            from_address text NOT NULL,
            updated_by uuid,
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        """;

    internal static async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
