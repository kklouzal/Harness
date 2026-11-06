/// <summary>
/// SSH keys, hosts and the inventory frame (docs/design/ssh-implementation.md section 3). Both owner tables are
/// private under row-level security; a host's key must be its owner's own.
/// </summary>
internal static class SshSchema
{
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS ssh_keys (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            name text NOT NULL CHECK (char_length(name) BETWEEN 1 AND 64 AND name = btrim(name)),
            algorithm text NOT NULL CHECK (algorithm IN ('ssh-ed25519','ssh-rsa','ecdsa-sha2-nistp256','ecdsa-sha2-nistp384','ecdsa-sha2-nistp521')),
            public_key text NOT NULL CHECK (char_length(public_key) BETWEEN 16 AND 4096),
            fingerprint text NOT NULL CHECK (fingerprint ~ '^SHA256:[A-Za-z0-9+/]{43}$'),
            private_key bytea NOT NULL CHECK (octet_length(private_key) BETWEEN 38 AND 32805),
            origin text NOT NULL CHECK (origin IN ('generated','imported')),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (id, owner_user_id)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ssh_keys_owner_name_idx ON ssh_keys (owner_user_id, lower(name));

        CREATE TABLE IF NOT EXISTS ssh_hosts (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            name text NOT NULL CHECK (name ~ '^[a-z0-9][a-z0-9._-]{0,62}$'),
            address text NOT NULL CHECK (char_length(address) BETWEEN 1 AND 253),
            port integer NOT NULL DEFAULT 22 CHECK (port BETWEEN 1 AND 65535),
            username text NOT NULL CHECK (char_length(username) BETWEEN 1 AND 64),
            key_id uuid NOT NULL,
            platform text NOT NULL CHECK (platform IN ('linux','routeros','windows','other')),
            tags text[] NOT NULL DEFAULT '{}' CHECK (cardinality(tags) <= 16),
            notes text NOT NULL DEFAULT '' CHECK (char_length(notes) <= 2000),
            enabled boolean NOT NULL DEFAULT TRUE,
            host_key_algorithm text CHECK (char_length(host_key_algorithm) <= 64),
            host_key bytea CHECK (octet_length(host_key) <= 4096),
            host_key_fingerprint text CHECK (host_key_fingerprint ~ '^SHA256:[A-Za-z0-9+/]{43}$'),
            pinned_at timestamptz,
            mismatch_fingerprint text CHECK (mismatch_fingerprint ~ '^SHA256:[A-Za-z0-9+/]{43}$'),
            mismatch_at timestamptz,
            last_status text CHECK (char_length(last_status) <= 32),
            last_checked_at timestamptz,
            revision bigint NOT NULL DEFAULT 1,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (id, owner_user_id),
            UNIQUE (owner_user_id, name),
            FOREIGN KEY (key_id, owner_user_id) REFERENCES ssh_keys(id, owner_user_id) ON DELETE RESTRICT,
            -- A pin is all three fields or none.
            CHECK ((host_key IS NULL) = (host_key_algorithm IS NULL) AND (host_key IS NULL) = (host_key_fingerprint IS NULL)
                   AND (host_key IS NULL) = (pinned_at IS NULL))
        );
        CREATE INDEX IF NOT EXISTS ssh_hosts_key_idx ON ssh_hosts (key_id);

        -- [Harness SSH hosts] (section 5), one table per frame kind like node_frames.
        CREATE TABLE IF NOT EXISTS ssh_frames (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            state_key text NOT NULL CHECK(char_length(state_key)=64),
            content text NOT NULL CHECK(char_length(content) BETWEEN 1 AND 8192),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,window_key,anchor_message_id)
        );
        CREATE INDEX IF NOT EXISTS ssh_frames_anchor_idx ON ssh_frames(anchor_message_id);
        CREATE INDEX IF NOT EXISTS ssh_frames_run_idx ON ssh_frames(run_id);
        """;
}
