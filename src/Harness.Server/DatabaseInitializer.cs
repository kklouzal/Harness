using Npgsql;

internal sealed class DatabaseInitializer(
    IConfiguration configuration,
    DatabaseInitializationReadiness readiness,
    ILogger<DatabaseInitializer> logger) : IHostedService
{
    // Added before the module schemas, where every schema has had it; ProviderScopeMigration owns its key.
    internal const string SkillLearningProviderMigrationSql = """
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_skill_learning_provider_id uuid;
        """;

    private static readonly string AgentPromptBytesSql =
        FeatureEndpoints.MaxSystemPromptBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static readonly string ChannelLabelLengthSql =
        ChannelSenderLabel.MaximumLabelLength.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static readonly string AttachmentFileBytesSql =
        AttachmentLimits.MediaCeilingBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // Shares the provider validators' timeout bound with stored providers and provider snapshots.
    internal static readonly string MaxRequestTimeoutSecondsSql =
        HarnessProviderLimits.MaxRequestTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // Shares the API validator's agent prompt bound, so the two cannot drift apart.
    private static readonly string BootstrapSql = $$"""
        CREATE TABLE IF NOT EXISTS users (
            id uuid PRIMARY KEY,
            display_name text NOT NULL
        );

        CREATE TABLE IF NOT EXISTS runtime_settings (
            singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
            reserved_completion_tokens integer NOT NULL CHECK (reserved_completion_tokens BETWEEN 1 AND 131072),
            foreground_exec_timeout_seconds integer NOT NULL DEFAULT 900
                CONSTRAINT runtime_settings_foreground_exec_timeout_check
                CHECK (foreground_exec_timeout_seconds BETWEEN 1 AND 86400),
            background_exec_timeout_seconds integer NOT NULL DEFAULT 3600
                CONSTRAINT runtime_settings_background_exec_timeout_check
                CHECK (background_exec_timeout_seconds BETWEEN 1 AND 604800),
            interactive_session_limit integer NOT NULL DEFAULT 3
                CONSTRAINT runtime_settings_interactive_session_limit_check
                CHECK (interactive_session_limit BETWEEN 1 AND 8),
            archive_summary_target_characters integer NOT NULL DEFAULT 4096
                CONSTRAINT runtime_settings_archive_summary_target_characters_check
                CHECK (archive_summary_target_characters BETWEEN 512 AND 32768),
            recent_summary_target_characters integer NOT NULL DEFAULT 8192
                CONSTRAINT runtime_settings_recent_summary_target_characters_check
                CHECK (recent_summary_target_characters BETWEEN 512 AND 32768),
            revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );

        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS compaction_enable_thinking boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS compaction_prompt_caching boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS memory_prompt_caching boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS device_capture_retention_days integer NOT NULL DEFAULT 7
            CONSTRAINT runtime_settings_device_capture_retention_check CHECK (device_capture_retention_days BETWEEN 1 AND 365);
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS skill_learning_prompt_caching boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS prompt_caching_semantics_version smallint NOT NULL DEFAULT 1;
        DO $$ BEGIN
            ALTER TABLE runtime_settings ADD CONSTRAINT runtime_settings_summary_target_order_check
                CHECK (recent_summary_target_characters >= archive_summary_target_characters);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        INSERT INTO runtime_settings (
            singleton, reserved_completion_tokens,
            foreground_exec_timeout_seconds, background_exec_timeout_seconds,
            interactive_session_limit,
            archive_summary_target_characters, recent_summary_target_characters)
        VALUES (
            TRUE, @default_reserved_completion_tokens,
            @default_foreground_exec_timeout_seconds, @default_background_exec_timeout_seconds,
            @default_interactive_session_limit,
            @default_archive_summary_target_characters, @default_recent_summary_target_characters)
        ON CONFLICT (singleton) DO NOTHING;

        CREATE TABLE IF NOT EXISTS providers (
            id uuid PRIMARY KEY,
            -- Fixed by kind (ProviderScope): codex and claude-code have an owner, every other kind none.
            owner_user_id uuid REFERENCES users (id) ON DELETE CASCADE,
            name text NOT NULL CHECK (name = btrim(name) AND char_length(name) BETWEEN 1 AND 100),
            type text NOT NULL CHECK (
                type = btrim(type) AND char_length(type) BETWEEN 1 AND 100),
            base_url text,
            model text NOT NULL CHECK (model = btrim(model) AND char_length(model) BETWEEN 1 AND 500),
            request_timeout_seconds integer NOT NULL CONSTRAINT providers_request_timeout_seconds_check CHECK (
                request_timeout_seconds BETWEEN 1 AND {{MaxRequestTimeoutSecondsSql}}),
            enabled boolean NOT NULL DEFAULT TRUE,
            display_order integer NOT NULL CHECK (display_order >= 0),
            embedding_dimensions integer CHECK (embedding_dimensions BETWEEN 1 AND 4096),
            configuration jsonb NOT NULL DEFAULT '{}'::jsonb,
            CONSTRAINT providers_transport_check CHECK (
                base_url IS NULL OR (base_url = btrim(base_url) AND char_length(base_url) BETWEEN 1 AND 2000))
        );

        -- Advanced only by EmbeddingSpaceGuard when the served embedding space changes
        -- behind an unchanged record; part of the embedding index fingerprint once nonzero.
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS embedding_space_generation integer NOT NULL DEFAULT 0
            CHECK (embedding_space_generation >= 0);
        DO $migration$
        DECLARE
            actual record;
            expected record;
        BEGIN
            -- An older timeout bound is replaced; widening keeps every row valid.
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'providers'::regclass
                  AND conname = '__harness_expected_providers_request_timeout_seconds_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on providers';
            END IF;

            ALTER TABLE providers
                ADD CONSTRAINT __harness_expected_providers_request_timeout_seconds_check
                CHECK (request_timeout_seconds BETWEEN 1 AND {{MaxRequestTimeoutSecondsSql}})
                NOT VALID;
            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual FROM pg_constraint
            WHERE conrelid = 'providers'::regclass
              AND conname = 'providers_request_timeout_seconds_check';
            SELECT contype, conkey, conbin
            INTO STRICT expected FROM pg_constraint
            WHERE conrelid = 'providers'::regclass
              AND conname = '__harness_expected_providers_request_timeout_seconds_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE providers DROP CONSTRAINT __harness_expected_providers_request_timeout_seconds_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE providers VALIDATE CONSTRAINT providers_request_timeout_seconds_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE providers DROP CONSTRAINT providers_request_timeout_seconds_check;
                END IF;
                ALTER TABLE providers
                    RENAME CONSTRAINT __harness_expected_providers_request_timeout_seconds_check
                    TO providers_request_timeout_seconds_check;
                ALTER TABLE providers VALIDATE CONSTRAINT providers_request_timeout_seconds_check;
            END IF;
        END
        $migration$;
        DO $$ BEGIN
            ALTER TABLE providers ADD CONSTRAINT providers_configuration_check CHECK (
                jsonb_typeof(configuration) = 'object'
                AND octet_length(configuration::text) <= 65536);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        CREATE INDEX IF NOT EXISTS providers_owner_order_idx
            ON providers (owner_user_id, display_order, id);

        -- One instance row (no owner) with the capability-qualified defaults, and at most one private row per
        -- owner holding only a Chat preference. ProviderScopeMigration adds the rules for both.
        CREATE TABLE IF NOT EXISTS provider_defaults (
            owner_user_id uuid REFERENCES users (id) ON DELETE CASCADE,
            default_chat_provider_id uuid,
            default_compaction_provider_id uuid,
            default_memory_curator_provider_id uuid,
            default_embedding_provider_id uuid,
            default_speech_to_text_provider_id uuid,
            default_text_to_speech_provider_id uuid,
            default_image_generation_provider_id uuid,
            CONSTRAINT provider_defaults_scope_key UNIQUE NULLS NOT DISTINCT (owner_user_id)
        );

        -- One row for the instance: the deployment's provider configuration is imported once, whatever accounts come later.
        CREATE TABLE IF NOT EXISTS provider_registry_imports (
            singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
            chat_imported boolean NOT NULL DEFAULT FALSE,
            compaction_imported boolean NOT NULL DEFAULT FALSE,
            embedding_imported boolean NOT NULL DEFAULT FALSE,
            imported_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );


        CREATE TABLE IF NOT EXISTS agents (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            name text NOT NULL CHECK (name = btrim(name) AND char_length(name) BETWEEN 1 AND 100),
            system_prompt text NOT NULL CONSTRAINT agents_system_prompt_bytes_check CHECK (octet_length(system_prompt) <= {{AgentPromptBytesSql}}),
            UNIQUE (id, owner_user_id)
        );

        DO $migration$
        BEGIN
            -- A different (older, smaller) byte bound is replaced; widening keeps every row valid.
            IF EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid = 'agents'::regclass AND conname = 'agents_system_prompt_bytes_check'
                  AND pg_get_constraintdef(oid) <> 'CHECK ((octet_length(system_prompt) <= {{AgentPromptBytesSql}}))') THEN
                ALTER TABLE agents DROP CONSTRAINT agents_system_prompt_bytes_check;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid = 'agents'::regclass AND conname = 'agents_system_prompt_bytes_check') THEN
                ALTER TABLE agents ADD CONSTRAINT agents_system_prompt_bytes_check
                    CHECK (octet_length(system_prompt) <= {{AgentPromptBytesSql}});
            END IF;
        END
        $migration$;

        CREATE INDEX IF NOT EXISTS agents_owner_name_idx
            ON agents (owner_user_id, name, id);

        CREATE TABLE IF NOT EXISTS agent_memory_wiki_pages (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            path text NOT NULL CHECK (
                path = btrim(path)
                AND path = lower(path)
                AND char_length(path) BETWEEN 1 AND 500
                AND path ~ '^[a-z0-9][a-z0-9._/-]*$'
                AND path !~ '//'
                AND path !~ '(^|/)\\.{1,2}(/|$)'
                AND right(path, 1) <> '/'),
            title text NOT NULL CHECK (
                title = btrim(title) AND char_length(title) BETWEEN 1 AND 200),
            markdown text NOT NULL CHECK (
                btrim(markdown) <> '' AND octet_length(markdown) <= 1048576),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id, agent_id),
            UNIQUE (owner_user_id, agent_id, path),
            CHECK (updated_at >= created_at)
        );

        CREATE INDEX IF NOT EXISTS agent_memory_wiki_pages_scope_updated_idx
            ON agent_memory_wiki_pages (owner_user_id, agent_id, updated_at DESC, path);

        CREATE TABLE IF NOT EXISTS memory_write_candidates (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            action text NOT NULL DEFAULT 'remember'
                CHECK (action IN ('remember', 'revise', 'forget')),
            content text NOT NULL CHECK (
                content = btrim(content) AND char_length(content) BETWEEN 1 AND 32768),
            content_hash bytea NOT NULL CHECK (octet_length(content_hash) = 32),
            origin text NOT NULL DEFAULT 'explicit'
                CHECK (origin IN ('explicit', 'dream')),
            effective_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            evidence_message_ids uuid[] NOT NULL DEFAULT ARRAY[]::uuid[],
            dream_maintenance_run_id uuid,
            status text NOT NULL DEFAULT 'pending'
                CHECK (status IN ('pending', 'processing', 'curated', 'failed')),
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            unavailable_attempts integer NOT NULL DEFAULT 0 CHECK (unavailable_attempts >= 0),
            available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            locked_at timestamp with time zone,
            lease_id uuid,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 1000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT memory_write_candidates_owner_fkey
                FOREIGN KEY (owner_user_id) REFERENCES users (id) ON DELETE CASCADE,
            CONSTRAINT memory_write_candidates_agent_fkey
                FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            CONSTRAINT memory_write_candidates_scope_key UNIQUE (id, owner_user_id, agent_id),
            CONSTRAINT memory_write_candidates_updated_check CHECK (updated_at >= created_at),
            CONSTRAINT memory_write_candidates_locked_state_check CHECK ((status = 'processing') = (locked_at IS NOT NULL)),
            CONSTRAINT memory_write_candidates_lease_state_check CHECK ((status = 'processing') = (lease_id IS NOT NULL)),
            CONSTRAINT memory_write_candidates_evidence_check
                CHECK ((origin = 'explicit' AND cardinality(evidence_message_ids) = 0)
                    OR (origin = 'dream' AND cardinality(evidence_message_ids) > 0))
        );

        CREATE INDEX IF NOT EXISTS memory_write_candidates_available_idx
            ON memory_write_candidates (available_at, created_at, id)
            WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS memory_write_candidates_scope_idx
            ON memory_write_candidates (owner_user_id, agent_id, created_at, id);

        CREATE UNIQUE INDEX IF NOT EXISTS memory_write_candidates_active_content_idx
            ON memory_write_candidates (
                owner_user_id,
                agent_id,
                origin,
                action,
                content_hash)
            WHERE status IN ('pending', 'processing') AND origin='explicit';

        CREATE TABLE IF NOT EXISTS conversations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            title text NOT NULL CHECK (title = btrim(title) AND char_length(title) BETWEEN 1 AND 200),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id)
        );

        CREATE INDEX IF NOT EXISTS conversations_owner_agent_title_idx
            ON conversations (owner_user_id, agent_id, title, id);

        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS provider_id uuid;
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS selected_model text;
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS reasoning_effort text;
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS provider_continuation_id text;
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS provider_continuation_fingerprint text;
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'conversations'::regclass
                  AND conname = 'conversations_provider_continuation_id_check') THEN
                ALTER TABLE conversations
                    ADD CONSTRAINT conversations_provider_continuation_id_check CHECK (
                        provider_continuation_id IS NULL OR
                        (provider_continuation_id = btrim(provider_continuation_id)
                         AND char_length(provider_continuation_id) BETWEEN 1 AND 500));
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'conversations'::regclass
                  AND conname = 'conversations_provider_continuation_fingerprint_check') THEN
                ALTER TABLE conversations
                    ADD CONSTRAINT conversations_provider_continuation_fingerprint_check CHECK (
                        (provider_continuation_id IS NULL AND provider_continuation_fingerprint IS NULL)
                        OR (provider_continuation_id IS NOT NULL
                            AND provider_continuation_fingerprint ~ '^[0-9a-f]{64}$'));
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'conversations'::regclass AND conname = 'conversations_provider_selection_check') THEN
                ALTER TABLE conversations ADD CONSTRAINT conversations_provider_selection_check CHECK (
                    (selected_model IS NULL OR
                        (selected_model = btrim(selected_model) AND char_length(selected_model) BETWEEN 1 AND 500)) AND
                    (reasoning_effort IS NULL OR
                        (reasoning_effort = btrim(reasoning_effort) AND char_length(reasoning_effort) BETWEEN 1 AND 100)));
            END IF;
        END
        $migration$;

        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'conversations'::regclass
                  AND conname = 'conversations_provider_fkey'
            ) THEN
                ALTER TABLE conversations ADD CONSTRAINT conversations_provider_fkey
                    FOREIGN KEY (provider_id) REFERENCES providers (id);
            END IF;
        END
        $migration$;

        CREATE TABLE IF NOT EXISTS messages (
            id uuid PRIMARY KEY,
            conversation_id uuid NOT NULL REFERENCES conversations (id) ON DELETE CASCADE,
            role text NOT NULL CONSTRAINT messages_role_check CHECK (role IN ('user', 'assistant')),
            content text NOT NULL
                CONSTRAINT messages_content_check
                CHECK (btrim(content) <> '' AND octet_length(content) <= 1048576),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );

        CREATE INDEX IF NOT EXISTS messages_conversation_order_idx
            ON messages (conversation_id, created_at, id);

        CREATE TABLE IF NOT EXISTS runs (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            request_id text CONSTRAINT runs_request_id_check CHECK (
                request_id IS NULL OR (
                    request_id = btrim(request_id) AND char_length(request_id) BETWEEN 1 AND 200)),
            status text NOT NULL CONSTRAINT runs_status_check
                CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'cancelled')),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            started_at timestamp with time zone,
            completed_at timestamp with time zone,
            error text CHECK (error IS NULL OR char_length(error) <= 1000),
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );

        CREATE INDEX IF NOT EXISTS runs_owner_conversation_order_idx
            ON runs (owner_user_id, conversation_id, created_at, id);

        CREATE INDEX IF NOT EXISTS runs_queued_claim_order_idx
            ON runs (created_at, id)
            WHERE status = 'queued';

        -- Canonical user messages can acquire steering/wake content after admission.
        -- Keep request identity independent of that mutable transcript. Legacy rows
        -- stay null because their original content cannot be safely reconstructed.
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS request_content_sha256 bytea;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS request_answer_to_question_id uuid;
        DO $$ BEGIN
            ALTER TABLE runs ADD CONSTRAINT runs_request_content_sha256_check
                CHECK (request_content_sha256 IS NULL
                    OR (request_id IS NOT NULL AND octet_length(request_content_sha256)=32));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS prompt_tokens bigint;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS completion_tokens bigint;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS total_tokens bigint;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS cached_prompt_tokens bigint;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS cache_write_prompt_tokens bigint;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_context_tokens bigint;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_context_maximum_tokens bigint;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_metrics jsonb;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_id uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_name text;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_type text;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_base_url text;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_model text;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_configuration jsonb DEFAULT '{}'::jsonb;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_reasoning_effort text;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_request_timeout_seconds integer;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_continuation_id text;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_native_turn_id text;
        -- Nullable channel provenance is deliberately stored on Core runs rather
        -- than inferred from an adapter outbox. It lets internally-generated
        -- follow-up turns return to their originating channel without making
        -- Web/cron turns visible outside their own conversation surface.
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS channel_origin_event_id uuid;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'runs'::regclass AND conname = 'runs_provider_native_ids_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_provider_native_ids_check CHECK (
                    (provider_continuation_id IS NULL OR
                     (provider_continuation_id = btrim(provider_continuation_id)
                      AND char_length(provider_continuation_id) BETWEEN 1 AND 500))
                    AND
                    (provider_native_turn_id IS NULL OR
                     (provider_native_turn_id = btrim(provider_native_turn_id)
                      AND char_length(provider_native_turn_id) BETWEEN 1 AND 500)));
            END IF;
        END
        $migration$;
        DO $migration$
        DECLARE
            actual record;
            expected record;
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'runs'::regclass
                  AND conname = '__harness_expected_runs_provider_snapshot_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on runs';
            END IF;

            ALTER TABLE runs
                ADD CONSTRAINT __harness_expected_runs_provider_snapshot_check CHECK (
                    provider_name = btrim(provider_name) AND char_length(provider_name) BETWEEN 1 AND 100 AND
                    provider_type = btrim(provider_type) AND
                    char_length(provider_type) BETWEEN 1 AND 100 AND
                    (provider_base_url IS NULL OR
                        (provider_base_url = btrim(provider_base_url)
                         AND char_length(provider_base_url) BETWEEN 1 AND 2000)) AND
                    provider_model = btrim(provider_model) AND char_length(provider_model) BETWEEN 1 AND 500 AND
                    (provider_configuration IS NULL OR (
                        jsonb_typeof(provider_configuration) = 'object' AND
                        octet_length(provider_configuration::text) <= 65536)) AND
                    (provider_reasoning_effort IS NULL OR
                        (provider_reasoning_effort = btrim(provider_reasoning_effort)
                         AND char_length(provider_reasoning_effort) BETWEEN 1 AND 100)) AND
                    provider_request_timeout_seconds BETWEEN 1 AND {{MaxRequestTimeoutSecondsSql}}
                ) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'runs'::regclass
              AND conname = 'runs_provider_snapshot_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'runs'::regclass
              AND conname = '__harness_expected_runs_provider_snapshot_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE runs
                    DROP CONSTRAINT __harness_expected_runs_provider_snapshot_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE runs VALIDATE CONSTRAINT runs_provider_snapshot_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE runs DROP CONSTRAINT runs_provider_snapshot_check;
                END IF;
                ALTER TABLE runs
                    RENAME CONSTRAINT __harness_expected_runs_provider_snapshot_check
                    TO runs_provider_snapshot_check;
                ALTER TABLE runs VALIDATE CONSTRAINT runs_provider_snapshot_check;
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'runs'::regclass AND conname = 'runs_cached_prompt_tokens_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_cached_prompt_tokens_check CHECK (
                    cached_prompt_tokens IS NULL OR
                    (cached_prompt_tokens >= 0 AND prompt_tokens IS NOT NULL AND cached_prompt_tokens <= prompt_tokens));
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'runs'::regclass AND conname = 'runs_cache_write_prompt_tokens_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_cache_write_prompt_tokens_check CHECK (
                    cache_write_prompt_tokens IS NULL OR
                    (cache_write_prompt_tokens >= 0 AND prompt_tokens IS NOT NULL AND cache_write_prompt_tokens <= prompt_tokens));
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'runs'::regclass AND conname = 'runs_provider_metrics_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_provider_metrics_check CHECK (
                    provider_metrics IS NULL OR
                    (jsonb_typeof(provider_metrics) = 'object'
                     AND octet_length(provider_metrics::text) <= 4096));
            END IF;
        END
        $migration$;

        CREATE UNIQUE INDEX IF NOT EXISTS runs_one_active_per_conversation_idx
            ON runs (conversation_id)
            WHERE status IN ('queued', 'running');

        CREATE UNIQUE INDEX IF NOT EXISTS runs_conversation_request_id_idx
            ON runs (conversation_id, request_id)
            WHERE request_id IS NOT NULL;

        -- User-originated in-flight steering is idempotent and auditable. A pending
        -- row closes the small commit-to-provider delivery gap: an identical retry
        -- may safely re-offer the instruction without appending it to history twice.
        CREATE TABLE IF NOT EXISTS run_steering_requests (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            run_id uuid NOT NULL REFERENCES runs (id) ON DELETE CASCADE,
            request_id text NOT NULL CHECK (
                request_id=btrim(request_id)
                AND char_length(request_id) BETWEEN 1 AND 200),
            content text NOT NULL CHECK (
                btrim(content) <> '' AND char_length(content) <= 20000),
            disposition text NOT NULL CHECK (disposition IN ('steer','restart')),
            delivery_status text NOT NULL CHECK (
                delivery_status IN ('pending','delivered')),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            delivered_at timestamp with time zone,
            UNIQUE (run_id, request_id),
            CHECK ((delivery_status='pending' AND delivered_at IS NULL)
                   OR (delivery_status='delivered' AND delivered_at IS NOT NULL))
        );

        CREATE INDEX IF NOT EXISTS run_steering_requests_conversation_time_idx
            ON run_steering_requests (conversation_id, created_at, id);

        -- Provider-neutral, conversation-local wakeups. The producer records one
        -- bounded event; Core either steers an opted-in compatible active run,
        -- appends at a safe provider boundary, or admits the next ordinary turn.
        -- A nullable delivered_at keeps the lifecycle small and restart-safe.
        CREATE TABLE IF NOT EXISTS conversation_wakes (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            kind text NOT NULL,
            source_id uuid NOT NULL,
            content text NOT NULL,
            wake_at timestamp with time zone NOT NULL,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            delivered_at timestamp with time zone,
            delivery_kind text CHECK (
                delivery_kind IS NULL OR delivery_kind IN ('steer','boundary','turn','observed')),
            delivered_run_id uuid,
            channel_origin_event_id uuid,
            steering_run_id uuid REFERENCES runs(id) ON DELETE SET NULL,
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (kind, source_id),
            CHECK ((delivered_at IS NULL AND delivery_kind IS NULL
                    AND delivered_run_id IS NULL)
                   OR (delivered_at IS NOT NULL AND delivery_kind IS NOT NULL
                       AND delivered_run_id IS NOT NULL)),
            CHECK (delivered_at IS NULL OR delivered_at >= created_at),
            CONSTRAINT conversation_wakes_kind_check CHECK (kind IN ('exec_job','timer','runtime','subagent')),
            CONSTRAINT conversation_wakes_content_check CHECK (
                content=btrim(content) AND char_length(content) BETWEEN 1 AND CASE WHEN kind='subagent' THEN 10000 ELSE 2000 END)
        );

        CREATE INDEX IF NOT EXISTS conversation_wakes_due_idx
            ON conversation_wakes (wake_at, created_at, id)
            WHERE delivered_at IS NULL;
        CREATE INDEX IF NOT EXISTS conversation_wakes_conversation_due_idx
            ON conversation_wakes (conversation_id, wake_at, created_at, id)
            WHERE delivered_at IS NULL;

        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'conversations'::regclass
                  AND conname = 'conversations_id_owner_agent_key'
            ) THEN
                ALTER TABLE conversations
                    ADD CONSTRAINT conversations_id_owner_agent_key
                    UNIQUE (id, owner_user_id, agent_id);
            END IF;

            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'runs'::regclass
                  AND conname = 'runs_id_owner_conversation_key'
            ) THEN
                ALTER TABLE runs
                    ADD CONSTRAINT runs_id_owner_conversation_key
                    UNIQUE (id, owner_user_id, conversation_id);
            END IF;
        END
        $migration$;

        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'run_steering_requests'::regclass
                  AND conname = 'run_steering_requests_run_identity_fkey'
            ) THEN
                ALTER TABLE run_steering_requests
                    ADD CONSTRAINT run_steering_requests_run_identity_fkey
                    FOREIGN KEY (run_id, owner_user_id, conversation_id)
                    REFERENCES runs (id, owner_user_id, conversation_id)
                    ON DELETE CASCADE;
            END IF;
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'conversation_wakes'::regclass
                  AND conname = 'conversation_wakes_delivered_run_identity_fkey'
            ) THEN
                ALTER TABLE conversation_wakes
                    ADD CONSTRAINT conversation_wakes_delivered_run_identity_fkey
                    FOREIGN KEY (delivered_run_id, owner_user_id, conversation_id)
                    REFERENCES runs (id, owner_user_id, conversation_id)
                    ON DELETE CASCADE;
            END IF;
        END
        $migration$;

        CREATE TABLE IF NOT EXISTS cron_jobs (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            prompt text NOT NULL CHECK (
                btrim(prompt) <> '' AND char_length(prompt) <= 20000),
            interval_seconds integer NOT NULL CHECK (
                interval_seconds BETWEEN 60 AND 31536000),
            max_run_duration_seconds integer NOT NULL CHECK (
                max_run_duration_seconds BETWEEN 60 AND 2592000),
            isolated boolean NOT NULL DEFAULT false,
            one_shot boolean NOT NULL DEFAULT false,
            one_shot_run_id uuid,
            next_run_at timestamp with time zone NOT NULL,
            pending_due_at timestamp with time zone,
            revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                REFERENCES conversations (id, owner_user_id, agent_id) ON DELETE CASCADE,
            UNIQUE (conversation_id),
            UNIQUE (id, owner_user_id, agent_id, conversation_id),
            CHECK (updated_at >= created_at)
        );

        CREATE INDEX IF NOT EXISTS cron_jobs_owner_agent_created_idx
            ON cron_jobs (owner_user_id, agent_id, created_at, id);

        DO $$ BEGIN
            ALTER TABLE cron_jobs ADD CONSTRAINT cron_jobs_one_shot_run_check CHECK (
                one_shot_run_id IS NULL OR one_shot);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        CREATE TABLE IF NOT EXISTS cron_job_runs (
            cron_job_id uuid NOT NULL,
            run_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            scheduled_for timestamp with time zone NOT NULL,
            cancellation_requested_at timestamp with time zone,
            timed_out_at timestamp with time zone,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (cron_job_id, owner_user_id, agent_id, conversation_id)
                REFERENCES cron_jobs (id, owner_user_id, agent_id, conversation_id)
                ON DELETE CASCADE,
            FOREIGN KEY (run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT cron_job_runs_cancellation_requested_check CHECK (
                cancellation_requested_at IS NULL
                OR cancellation_requested_at >= created_at),
            CONSTRAINT cron_job_runs_timeout_request_check CHECK (
                timed_out_at IS NULL OR (
                    cancellation_requested_at IS NOT NULL
                    AND timed_out_at >= cancellation_requested_at))
        );

        CREATE INDEX IF NOT EXISTS cron_job_runs_job_created_idx
            ON cron_job_runs (cron_job_id, created_at DESC, run_id DESC);

        ALTER TABLE messages ADD COLUMN IF NOT EXISTS owner_user_id uuid NOT NULL;

        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'vector') THEN
                RAISE EXCEPTION 'required PostgreSQL extension "vector" is not installed in this database; install it with a privileged migration before starting Harness'
                    USING ERRCODE = '55000';
            END IF;
        END
        $migration$;

        CREATE TABLE IF NOT EXISTS agent_memories (
            memory_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            source_message_id uuid NOT NULL UNIQUE REFERENCES messages (id) ON DELETE CASCADE,
            role text NOT NULL CHECK (role IN ('user', 'assistant')),
            content text NOT NULL
                CONSTRAINT agent_memories_content_check
                CHECK (btrim(content) <> '' AND octet_length(content) <= 1048576),
            content_hash bytea,
            embedding public.vector NOT NULL,
            embedding_provider text NOT NULL DEFAULT 'legacy'
                CHECK (embedding_provider = btrim(embedding_provider)
                       AND char_length(embedding_provider) BETWEEN 1 AND 2000),
            embedding_model text NOT NULL
                CHECK (embedding_model = btrim(embedding_model) AND char_length(embedding_model) BETWEEN 1 AND 500),
            embedding_dimensions integer NOT NULL
                CHECK (embedding_dimensions BETWEEN 1 AND 4096
                       AND public.vector_dims(embedding) = embedding_dimensions),
            index_version integer NOT NULL DEFAULT 1 CHECK (index_version >= 1),
            created_at timestamp with time zone NOT NULL,
            embedded_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS agent_memory_recall_suppressions (
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            memory_id uuid NOT NULL,
            request_id uuid NOT NULL,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            PRIMARY KEY (owner_user_id, agent_id, memory_id)
        );

        CREATE TABLE IF NOT EXISTS memory_index_jobs (
            source_message_id uuid PRIMARY KEY REFERENCES messages (id) ON DELETE CASCADE,
            memory_id uuid,
            attempts bigint NOT NULL DEFAULT 0 CHECK (attempts >= 0)
                CONSTRAINT memory_index_jobs_attempts_json_safe
                CHECK (attempts BETWEEN 0 AND {{ProviderTelemetryContract.MaxJsonSafeInteger}}),
            available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            locked_at timestamp with time zone,
            lease_id uuid,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 1000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS failure_attempts integer NOT NULL DEFAULT 0
            CHECK(failure_attempts BETWEEN 0 AND 8);
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS failure_kind text
            CHECK(failure_kind IN ('transient','permanent','configuration','protocol','unexpected'));
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS failure_code text
            CHECK(failure_code IS NULL OR failure_code ~ '^[a-z_0-9]{1,80}$');
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS quarantined_at timestamp with time zone;
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS provider_fingerprint bytea
            CHECK(provider_fingerprint IS NULL OR octet_length(provider_fingerprint)=32);
        DO $$ BEGIN
            ALTER TABLE memory_index_jobs ADD CONSTRAINT memory_index_jobs_lease_check
                CHECK ((locked_at IS NULL) = (lease_id IS NULL));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        -- A job belongs to its source message's owner. The column is that owner, derived whenever a write names the source
        -- or the owner (a message's owner never changes: its composite keys hold it to its conversation's), so each owner's
        -- claim reads only its own due jobs, in order, instead of walking every owner's backlog through messages.
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS owner_user_id uuid NOT NULL;
        CREATE OR REPLACE FUNCTION harness_memory_index_job_owner() RETURNS trigger
            LANGUAGE plpgsql AS $owner$
        BEGIN
            SELECT owner_user_id INTO NEW.owner_user_id FROM messages WHERE id = NEW.source_message_id;
            IF NOT FOUND THEN
                -- Absent or another owner's (row-level security hides it): the foreign key's refusal, either way.
                RAISE EXCEPTION 'The memory index job''s source message does not exist.'
                    USING ERRCODE = 'foreign_key_violation', CONSTRAINT = 'memory_index_jobs_source_message_id_fkey';
            END IF;
            RETURN NEW;
        END $owner$;
        DO $owner$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'memory_index_jobs'::regclass AND tgname = 'memory_index_jobs_owner') THEN
                CREATE TRIGGER memory_index_jobs_owner BEFORE INSERT OR UPDATE OF source_message_id, owner_user_id ON memory_index_jobs
                    FOR EACH ROW EXECUTE FUNCTION harness_memory_index_job_owner();
            END IF;
        END $owner$;
        -- The claim reads only jobs that are not quarantined (an owner without an embedding provider quarantines every
        -- new message), and the embedding guard only asks whether an owner has any job.
        CREATE INDEX IF NOT EXISTS memory_index_jobs_owner_due_idx
            ON memory_index_jobs (owner_user_id, available_at, created_at, source_message_id)
            WHERE quarantined_at IS NULL;
        CREATE INDEX IF NOT EXISTS memory_index_jobs_owner_idx ON memory_index_jobs (owner_user_id);

        CREATE OR REPLACE FUNCTION harness_validate_agent_memory()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        DECLARE
            source record;
        BEGIN
            SELECT m.conversation_id, m.role, m.content, m.created_at,
                   c.owner_user_id, c.agent_id
            INTO source
            FROM messages m
            JOIN conversations c ON c.id = m.conversation_id
            WHERE m.id = NEW.source_message_id;

            IF NOT FOUND
               OR source.conversation_id <> NEW.conversation_id
               OR source.owner_user_id <> NEW.owner_user_id
               OR source.agent_id <> NEW.agent_id
               OR source.role <> NEW.role
               OR source.created_at <> NEW.created_at THEN
                RAISE EXCEPTION 'agent memory source does not match its durable message and agent scope';
            END IF;

            RETURN NEW;
        END
        $function$;

        DROP TRIGGER IF EXISTS agent_memories_source_valid ON agent_memories;
        CREATE TRIGGER agent_memories_source_valid
        BEFORE INSERT OR UPDATE ON agent_memories
        FOR EACH ROW EXECUTE FUNCTION harness_validate_agent_memory();

        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'messages'::regclass
                  AND conname = 'messages_id_owner_conversation_key'
            ) THEN
                ALTER TABLE messages
                    ADD CONSTRAINT messages_id_owner_conversation_key
                    UNIQUE (id, owner_user_id, conversation_id);
            END IF;
        END
        $migration$;

        ALTER TABLE messages ADD COLUMN IF NOT EXISTS run_id uuid;
        ALTER TABLE messages ADD COLUMN IF NOT EXISTS run_sequence integer;
        ALTER TABLE messages ADD COLUMN IF NOT EXISTS completion_tokens bigint
            CHECK (completion_tokens >= 0);
        ALTER TABLE messages ADD COLUMN IF NOT EXISTS cumulative_completion_tokens bigint
            CHECK (cumulative_completion_tokens >= 0);

        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'messages'::regclass AND conname = 'messages_owner_conversation_fkey') THEN
                ALTER TABLE messages ADD CONSTRAINT messages_owner_conversation_fkey
                    FOREIGN KEY (conversation_id, owner_user_id)
                    REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE;
            END IF;
        END
        $migration$;

        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'messages'::regclass
                  AND conname = 'messages_run_owner_required_check'
            ) THEN
                ALTER TABLE messages
                    ADD CONSTRAINT messages_run_owner_required_check
                    CHECK (run_id IS NULL OR owner_user_id IS NOT NULL);
            END IF;
        END
        $migration$;

        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'messages'::regclass AND conname = 'messages_run_role_check') THEN
                ALTER TABLE messages ADD CONSTRAINT messages_run_role_check
                    CHECK (run_id IS NULL OR role IN ('user', 'assistant'));
            END IF;
        END
        $migration$;

        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'messages'::regclass AND conname = 'messages_run_identity_fkey') THEN
                ALTER TABLE messages ADD CONSTRAINT messages_run_identity_fkey
                    FOREIGN KEY (run_id, owner_user_id, conversation_id)
                    REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE;
            END IF;
        END
        $migration$;

        CREATE INDEX IF NOT EXISTS messages_run_identity_idx
            ON messages (run_id, owner_user_id, conversation_id)
            WHERE run_id IS NOT NULL;

        -- Per-owner keyset scans of messages (the memory index sweep) must not walk other owners' rows.
        CREATE INDEX IF NOT EXISTS messages_owner_id_idx ON messages (owner_user_id, id);

        CREATE UNIQUE INDEX IF NOT EXISTS messages_run_user_idx
            ON messages (run_id)
            WHERE run_id IS NOT NULL AND role = 'user';

        CREATE TABLE IF NOT EXISTS reasoning_messages (
            id uuid CONSTRAINT reasoning_messages_pkey PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            run_id uuid NOT NULL,
            run_sequence integer NOT NULL
                CONSTRAINT reasoning_messages_run_sequence_check CHECK (run_sequence >= 0),
            content text NOT NULL
                CONSTRAINT reasoning_messages_content_check CHECK (octet_length(content) BETWEEN 1 AND 1048576),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT reasoning_messages_owner_user_fkey
                FOREIGN KEY (owner_user_id) REFERENCES users (id) ON DELETE CASCADE,
            CONSTRAINT reasoning_messages_owner_conversation_fkey
                FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            CONSTRAINT reasoning_messages_run_identity_fkey
                FOREIGN KEY (run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT reasoning_messages_run_id_run_sequence_key UNIQUE (run_id, run_sequence)
        );

        CREATE TABLE IF NOT EXISTS tool_executions (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            run_id uuid NOT NULL,
            sequence integer NOT NULL CONSTRAINT tool_executions_sequence_check
                CHECK (sequence > 0),
            run_sequence integer NOT NULL CONSTRAINT tool_executions_run_sequence_check
                CHECK (run_sequence >= 0),
            provider_call_id text NOT NULL
                CONSTRAINT tool_executions_provider_call_id_check
                    CHECK (provider_call_id = btrim(provider_call_id)
                           AND char_length(provider_call_id) BETWEEN 1 AND 200),
            provider_turn_id uuid,
            provider_tool_name text CONSTRAINT tool_executions_provider_tool_name_check
                CHECK (provider_tool_name IS NULL OR
                       (provider_tool_name = btrim(provider_tool_name)
                        AND char_length(provider_tool_name) BETWEEN 1 AND 100)),
            provider_arguments_json text CONSTRAINT tool_executions_provider_arguments_json_check
                CHECK (provider_arguments_json IS NULL OR
                       octet_length(provider_arguments_json) BETWEEN 1 AND 1048576),
            provider_result_content text CONSTRAINT tool_executions_provider_result_content_check
                CHECK (provider_result_content IS NULL OR
                       octet_length(provider_result_content) BETWEEN 1 AND 1048576),
            assistant_message_id uuid,
            provider_pair_summary text CONSTRAINT tool_executions_provider_pair_summary_check
                CHECK (provider_pair_summary IS NULL OR
                       octet_length(provider_pair_summary) BETWEEN 1 AND 1048576),
            provider_pair_summarized_at timestamp with time zone,
            provider_pair_compacted_at timestamp with time zone,
            raw_payload_retired_at timestamp with time zone,
            provider_received_tool_name text,
            provider_received_arguments_json text,
            provider_correction_note text,
            command text CONSTRAINT tool_executions_command_check CHECK (
                    command IS NULL OR
                    (btrim(command) <> '' AND char_length(command) <= 16384)),
            status text NOT NULL CONSTRAINT tool_executions_status_check CHECK (status IN (
                    'pending', 'running', 'succeeded', 'failed', 'timed_out',
                    'malformed_arguments', 'execution_failed')),
            stdout text NOT NULL DEFAULT '' CONSTRAINT tool_executions_stdout_check
                CHECK (octet_length(stdout) <= 65536),
            stderr text NOT NULL DEFAULT '' CONSTRAINT tool_executions_stderr_check
                CHECK (octet_length(stderr) <= 65536),
            error text CONSTRAINT tool_executions_error_check
                CHECK (error IS NULL OR char_length(error) <= 1000),
            exit_code integer,
            requested_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            started_at timestamp with time zone,
            completed_at timestamp with time zone,
            FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                REFERENCES conversations (id, owner_user_id, agent_id) ON DELETE CASCADE,
            FOREIGN KEY (run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT tool_executions_lifecycle_times_check CHECK (
                (status = 'pending' AND started_at IS NULL AND completed_at IS NULL)
                OR (status = 'running' AND started_at IS NOT NULL AND completed_at IS NULL)
                OR (status NOT IN ('pending', 'running') AND completed_at IS NOT NULL
                    AND completed_at >= COALESCE(started_at, requested_at))),
            CONSTRAINT tool_executions_command_status_check
                CHECK ((status = 'malformed_arguments') = (command IS NULL)),
            CONSTRAINT tool_executions_exit_code_terminal_status_check
                CHECK ((provider_tool_name IS NOT DISTINCT FROM 'exec_interactive' AND status = 'succeeded')
                    OR ((status IN ('succeeded', 'failed')) = (exit_code IS NOT NULL))),
            CONSTRAINT tool_executions_succeeded_exit_zero_check
                CHECK (status <> 'succeeded' OR provider_tool_name IS NOT DISTINCT FROM 'exec_interactive'
                    OR exit_code = 0),
            CONSTRAINT tool_executions_failed_exit_nonzero_check
                CHECK (status <> 'failed' OR exit_code <> 0),
            CONSTRAINT tool_executions_error_terminal_status_check CHECK (
                (status IN ('malformed_arguments', 'execution_failed') AND error IS NOT NULL)
                OR status = 'timed_out'
                OR (status NOT IN ('malformed_arguments', 'execution_failed', 'timed_out')
                    AND error IS NULL)),
            CONSTRAINT tool_executions_provider_payload_check CHECK (
                (provider_turn_id IS NULL
                 AND provider_tool_name IS NULL
                 AND provider_arguments_json IS NULL
                 AND assistant_message_id IS NULL)
                OR (provider_turn_id IS NOT NULL
                    AND provider_tool_name IS NOT NULL
                    AND (provider_arguments_json IS NOT NULL
                         OR raw_payload_retired_at IS NOT NULL))),
            CONSTRAINT tool_executions_provider_correction_check CHECK (
                (provider_received_tool_name IS NULL
                 OR (provider_received_tool_name = btrim(provider_received_tool_name)
                     AND char_length(provider_received_tool_name) BETWEEN 1 AND 100
                     AND provider_tool_name IS NOT NULL
                     AND provider_received_tool_name <> provider_tool_name))
                AND (provider_received_arguments_json IS NULL
                     OR (octet_length(provider_received_arguments_json) BETWEEN 1 AND 1048576
                         AND provider_arguments_json IS NOT NULL))
                AND (provider_correction_note IS NULL
                     OR char_length(provider_correction_note) BETWEEN 1 AND 1000)
                AND ((provider_received_tool_name IS NULL AND provider_received_arguments_json IS NULL)
                     OR status <> 'malformed_arguments')
                AND (raw_payload_retired_at IS NOT NULL
                     OR (provider_correction_note IS NULL)
                        = (provider_received_tool_name IS NULL AND provider_received_arguments_json IS NULL))),
            CONSTRAINT tool_executions_provider_result_lifecycle_check CHECK (
                provider_result_content IS NULL
                OR status NOT IN ('pending', 'running')),
            CONSTRAINT tool_executions_provider_summary_lifecycle_check CHECK (
                (provider_pair_summary IS NULL) = (provider_pair_summarized_at IS NULL)
                AND (provider_pair_summary IS NULL) = (provider_pair_compacted_at IS NULL)
                AND (provider_pair_compacted_at IS NULL
                     OR provider_pair_summarized_at = provider_pair_compacted_at)
                AND (raw_payload_retired_at IS NULL
                     OR (provider_pair_summary IS NOT NULL
                         AND provider_arguments_json IS NULL
                         AND provider_result_content IS NULL
                         AND raw_payload_retired_at >= provider_pair_compacted_at + interval '120 days'))),
            UNIQUE (run_id, sequence),
            UNIQUE (run_id, run_sequence),
            UNIQUE (run_id, provider_call_id)
        );

        CREATE OR REPLACE FUNCTION harness_validate_tool_execution_assistant_message()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF NEW.assistant_message_id IS NOT NULL
               AND NOT EXISTS (
                   SELECT 1 FROM messages m
                   WHERE m.id = NEW.assistant_message_id
                     AND m.owner_user_id = NEW.owner_user_id
                     AND m.conversation_id = NEW.conversation_id
                     AND m.run_id = NEW.run_id
                     AND m.role = 'assistant') THEN
                RAISE EXCEPTION 'tool execution assistant message does not match its owner, conversation, run, and role';
            END IF;
            RETURN NEW;
        END
        $function$;

        DROP TRIGGER IF EXISTS tool_executions_assistant_message_valid ON tool_executions;
        CREATE TRIGGER tool_executions_assistant_message_valid
        BEFORE INSERT OR UPDATE OF assistant_message_id, owner_user_id, conversation_id, run_id
        ON tool_executions
        FOR EACH ROW EXECUTE FUNCTION harness_validate_tool_execution_assistant_message();

        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'messages'::regclass
                  AND conname = 'messages_run_sequence_check'
            ) THEN
                ALTER TABLE messages
                    ADD CONSTRAINT messages_run_sequence_check
                    CHECK ((run_id IS NULL AND run_sequence IS NULL) OR
                           (run_id IS NOT NULL AND run_sequence IS NOT NULL AND run_sequence >= 0));
            END IF;
        END
        $migration$;

        CREATE UNIQUE INDEX IF NOT EXISTS messages_run_sequence_idx
            ON messages (run_id, run_sequence)
            WHERE run_id IS NOT NULL AND role = 'assistant';

        -- The evidence order skill learning reads: when each message and tool result last changed, always after the
        -- conversation's fence, the newest evidence a learning job has frozen. The names are historic: a goal ledger
        -- introduced them, and renaming live columns would gain nothing.
        ALTER TABLE messages
            ADD COLUMN IF NOT EXISTS goal_ledger_changed_at timestamp with time zone;
        ALTER TABLE tool_executions
            ADD COLUMN IF NOT EXISTS goal_ledger_changed_at timestamp with time zone;
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS goal_evidence_fence timestamptz;
        CREATE OR REPLACE FUNCTION goal_ledger_evidence_timestamp(
            owner_id uuid, target_conversation_id uuid, candidate timestamp with time zone)
        RETURNS timestamp with time zone LANGUAGE plpgsql AS $$
        DECLARE
            observed_through timestamp with time zone;
        BEGIN
            -- A learning job takes FOR UPDATE: it must wait for every evidence writer
            -- to commit. KEY SHARE remains compatible with cancellation's ordinary
            -- conversation UPDATE, avoiding a tool-row/conversation lock inversion.
            PERFORM 1 FROM conversations
            WHERE id=target_conversation_id AND owner_user_id=owner_id FOR KEY SHARE;
            SELECT goal_evidence_fence INTO observed_through FROM conversations
            WHERE id=target_conversation_id AND owner_user_id=owner_id;
            -- Evidence arriving after a job froze its snapshot must remain after
            -- that snapshot even when supplied timestamps are older.
            RETURN GREATEST(candidate, observed_through + interval '1 microsecond');
        END;
        $$;

        CREATE OR REPLACE FUNCTION stamp_inserted_goal_ledger_evidence()
        RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF TG_TABLE_NAME='messages' THEN
                NEW.goal_ledger_changed_at=goal_ledger_evidence_timestamp(
                    NEW.owner_user_id,NEW.conversation_id,NEW.created_at);
            ELSE
                NEW.goal_ledger_changed_at=goal_ledger_evidence_timestamp(
                    NEW.owner_user_id,NEW.conversation_id,NEW.completed_at);
            END IF;
            RETURN NEW;
        END;
        $$;
        DROP TRIGGER IF EXISTS messages_goal_ledger_insert ON messages;
        CREATE TRIGGER messages_goal_ledger_insert
            BEFORE INSERT ON messages FOR EACH ROW
            EXECUTE FUNCTION stamp_inserted_goal_ledger_evidence();
        DROP TRIGGER IF EXISTS tool_executions_goal_ledger_insert ON tool_executions;
        CREATE TRIGGER tool_executions_goal_ledger_insert
            BEFORE INSERT ON tool_executions FOR EACH ROW
            WHEN (NEW.completed_at IS NOT NULL)
            EXECUTE FUNCTION stamp_inserted_goal_ledger_evidence();
        DROP TRIGGER IF EXISTS tool_executions_goal_ledger_complete ON tool_executions;
        CREATE TRIGGER tool_executions_goal_ledger_complete
            BEFORE UPDATE OF completed_at ON tool_executions FOR EACH ROW
            WHEN (OLD.completed_at IS NULL AND NEW.completed_at IS NOT NULL)
            EXECUTE FUNCTION stamp_inserted_goal_ledger_evidence();

        CREATE TABLE IF NOT EXISTS conversation_input_appends (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            origin text NOT NULL CHECK (origin IN ('user_steering','internal_wake')),
            receipt text NOT NULL CHECK (length(receipt) BETWEEN 1 AND 4096),
            start_offset integer NOT NULL CHECK(start_offset>=0),
            end_offset integer NOT NULL CHECK(end_offset>start_offset),
            content_sha256 bytea NOT NULL CHECK(octet_length(content_sha256)=32),
            UNIQUE(message_id,start_offset)
        );
        -- messages.delivered_inputs: DeliveredInput.SchemaSql.
        CREATE OR REPLACE FUNCTION invalidate_edited_goal_ledger_evidence()
        RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE
            origin text := current_setting('harness.input_origin',true);
            receipt text := current_setting('harness.input_receipt',true);
            latest integer;
        BEGIN
            NEW.goal_ledger_changed_at=goal_ledger_evidence_timestamp(
                NEW.owner_user_id,NEW.conversation_id,clock_timestamp());
            PERFORM set_config('harness.input_origin','',true);
            PERFORM set_config('harness.input_receipt','',true);
            IF origin IN ('user_steering','internal_wake') AND length(receipt)>0
                AND starts_with(NEW.content,OLD.content) AND length(NEW.content)>length(OLD.content) THEN
                latest := GREATEST(
                    COALESCE((SELECT max(stored.run_sequence) FROM messages stored WHERE stored.run_id=NEW.run_id),0),
                    COALESCE((SELECT max(stored.run_sequence) FROM tool_executions stored WHERE stored.run_id=NEW.run_id),0));
                INSERT INTO conversation_input_appends(message_id,origin,receipt,start_offset,end_offset,content_sha256,
                    conversation_id,after_sequence,delivered_at)
                VALUES(NEW.id,origin,receipt,char_length(OLD.content),char_length(NEW.content),
                    sha256(convert_to(substring(NEW.content FROM char_length(OLD.content)+1),'UTF8')),
                    NEW.conversation_id,latest,clock_timestamp());
                IF NEW.run_sequence=0 THEN
                    IF latest>0 OR EXISTS (SELECT 1 FROM runs run WHERE run.id=NEW.run_id AND run.status='running') THEN
                        NEW.delivered_inputs := COALESCE(OLD.delivered_inputs,'[]'::jsonb) || jsonb_build_array(jsonb_build_array(
                            latest,char_length(OLD.content),char_length(NEW.content),origin='user_steering'));
                    END IF;
                END IF;
            ELSE
                NEW.delivered_inputs := NULL;
                DELETE FROM conversation_input_appends WHERE message_id=NEW.id;
                UPDATE execution_scopes
                SET evidence_epoch=evidence_epoch+1,provider_continuation_id=NULL,
                    provider_continuation_fingerprint=NULL,active_compaction_id=NULL
                WHERE id=NEW.execution_scope_id AND owner_user_id=NEW.owner_user_id;
            END IF;
            RETURN NEW;
        END;
        $$;
        DROP TRIGGER IF EXISTS messages_goal_ledger_edit ON messages;
        CREATE TRIGGER messages_goal_ledger_edit
            BEFORE UPDATE OF content ON messages FOR EACH ROW
            WHEN (OLD.content IS DISTINCT FROM NEW.content)
            EXECUTE FUNCTION invalidate_edited_goal_ledger_evidence();

        CREATE TABLE IF NOT EXISTS conversation_compactions (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            parent_compaction_id uuid,
            trigger_run_id uuid,
            is_context_reset boolean NOT NULL DEFAULT FALSE,
            status text NOT NULL CONSTRAINT conversation_compactions_status_check
                CHECK (status IN ('pending', 'succeeded', 'failed')),
            cutoff_kind text NOT NULL
                CHECK (cutoff_kind IN ('ordinary_turn', 'run', 'provider_turn')),
            cutoff_source_id uuid NOT NULL,
            cutoff_created_at timestamp with time zone NOT NULL,
            source_unit_count bigint NOT NULL CHECK (source_unit_count > 0),
            source_rendered_tokens bigint NOT NULL CHECK (source_rendered_tokens >= 0),
            source_digest text NOT NULL
                CHECK (source_digest ~ '^[0-9a-f]{64}$'),
            output_rendered_tokens bigint CHECK (output_rendered_tokens IS NULL OR output_rendered_tokens >= 0),
            context_tokens_before bigint CHECK (context_tokens_before IS NULL OR context_tokens_before >= 0),
            context_tokens_after bigint CHECK (context_tokens_after IS NULL OR context_tokens_after >= 0),
            context_maximum_tokens bigint CHECK (context_maximum_tokens IS NULL OR context_maximum_tokens > 0),
            protected_suffix_rendered_tokens bigint
                CHECK (protected_suffix_rendered_tokens IS NULL OR protected_suffix_rendered_tokens >= 0),
            context_usage_unit text NOT NULL DEFAULT 'tokens'
                CHECK (context_usage_unit IN ('tokens', 'utf8_bytes')),
            model text NOT NULL
                CHECK (model = btrim(model) AND char_length(model) BETWEEN 1 AND 500),
            content text CHECK (content IS NULL OR char_length(content) <= 100000),
            recent_content text CHECK (recent_content IS NULL OR char_length(recent_content) <= 100000),
            error text CHECK (error IS NULL OR char_length(error) <= 1000),
            payload_pruned_at timestamp with time zone,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamp with time zone,
            CONSTRAINT conversation_compactions_context_reduction_check CHECK (
                context_tokens_after IS NULL OR
                (context_tokens_before IS NOT NULL AND context_tokens_after < context_tokens_before)),
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id, conversation_id),
            FOREIGN KEY (parent_compaction_id, owner_user_id, conversation_id)
                REFERENCES conversation_compactions (id, owner_user_id, conversation_id),
            FOREIGN KEY (trigger_run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id),
            CONSTRAINT conversation_compactions_lifecycle_check CHECK (
                (status = 'pending' AND completed_at IS NULL AND content IS NULL AND recent_content IS NULL
                    AND output_rendered_tokens IS NULL AND error IS NULL) OR
                (status = 'succeeded' AND completed_at IS NOT NULL AND content IS NOT NULL AND recent_content IS NOT NULL
                    AND output_rendered_tokens IS NOT NULL AND error IS NULL) OR
                (status = 'failed' AND completed_at IS NOT NULL AND content IS NULL AND recent_content IS NULL
                    AND output_rendered_tokens IS NULL AND error IS NOT NULL)
            )
        );

        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_id uuid;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_name text;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_type text;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_base_url text;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_model text;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_configuration jsonb DEFAULT '{}'::jsonb;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_request_timeout_seconds integer;
        DO $migration$
        DECLARE
            actual record;
            expected record;
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'conversation_compactions'::regclass
                  AND conname = '__harness_expected_conversation_compactions_provider_snapshot_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on conversation_compactions';
            END IF;

            ALTER TABLE conversation_compactions
                ADD CONSTRAINT __harness_expected_conversation_compactions_provider_snapshot_check CHECK (
                    provider_name = btrim(provider_name) AND char_length(provider_name) BETWEEN 1 AND 100 AND
                    provider_type = btrim(provider_type) AND
                    char_length(provider_type) BETWEEN 1 AND 100 AND
                    (provider_base_url IS NULL OR
                        (provider_base_url = btrim(provider_base_url)
                         AND char_length(provider_base_url) BETWEEN 1 AND 2000)) AND
                    provider_model = btrim(provider_model) AND char_length(provider_model) BETWEEN 1 AND 500 AND
                    (provider_configuration IS NULL OR (
                        jsonb_typeof(provider_configuration) = 'object' AND
                        octet_length(provider_configuration::text) <= 65536)) AND
                    provider_request_timeout_seconds BETWEEN 1 AND {{MaxRequestTimeoutSecondsSql}}
                ) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'conversation_compactions'::regclass
              AND conname = 'conversation_compactions_provider_snapshot_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'conversation_compactions'::regclass
              AND conname = '__harness_expected_conversation_compactions_provider_snapshot_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE conversation_compactions
                    DROP CONSTRAINT __harness_expected_conversation_compactions_provider_snapshot_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE conversation_compactions
                        VALIDATE CONSTRAINT conversation_compactions_provider_snapshot_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE conversation_compactions
                        DROP CONSTRAINT conversation_compactions_provider_snapshot_check;
                END IF;
                ALTER TABLE conversation_compactions
                    RENAME CONSTRAINT __harness_expected_conversation_compactions_provider_snapshot_check
                    TO conversation_compactions_provider_snapshot_check;
                ALTER TABLE conversation_compactions
                    VALIDATE CONSTRAINT conversation_compactions_provider_snapshot_check;
            END IF;
        END
        $migration$;

        CREATE OR REPLACE FUNCTION snapshot_conversation_provider() RETURNS trigger AS $function$
        BEGIN
            IF NEW.provider_id IS NULL THEN
                NEW.provider_id := harness_effective_chat_provider(NEW.owner_user_id);
            END IF;
            IF NEW.selected_model IS NULL THEN
                SELECT model INTO NEW.selected_model
                FROM providers
                WHERE id = NEW.provider_id AND (owner_user_id IS NULL OR owner_user_id = NEW.owner_user_id);
            END IF;
            RETURN NEW;
        END
        $function$ LANGUAGE plpgsql;
        DROP TRIGGER IF EXISTS conversations_snapshot_provider ON conversations;
        CREATE TRIGGER conversations_snapshot_provider BEFORE INSERT ON conversations
            FOR EACH ROW EXECUTE FUNCTION snapshot_conversation_provider();

        CREATE OR REPLACE FUNCTION snapshot_run_provider() RETURNS trigger AS $function$
        BEGIN
            IF NEW.provider_id IS NULL THEN
                SELECT p.id, p.name, p.type, p.base_url, c.selected_model,
                       c.reasoning_effort, p.request_timeout_seconds, p.configuration
                INTO NEW.provider_id, NEW.provider_name, NEW.provider_type, NEW.provider_base_url,
                     NEW.provider_model, NEW.provider_reasoning_effort,
                     NEW.provider_request_timeout_seconds, NEW.provider_configuration
                FROM conversations c
                INNER JOIN providers p ON p.id = c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id = c.owner_user_id)
                WHERE c.id = NEW.conversation_id AND c.owner_user_id = NEW.owner_user_id;
            END IF;
            RETURN NEW;
        END
        $function$ LANGUAGE plpgsql;
        DROP TRIGGER IF EXISTS runs_snapshot_provider ON runs;
        CREATE TRIGGER runs_snapshot_provider BEFORE INSERT ON runs
            FOR EACH ROW EXECUTE FUNCTION snapshot_run_provider();

        CREATE OR REPLACE FUNCTION snapshot_compaction_provider() RETURNS trigger AS $function$
        BEGIN
            IF NEW.provider_id IS NULL THEN
                SELECT p.id, p.name, p.type, p.base_url, p.model,
                       p.request_timeout_seconds, p.configuration
                INTO NEW.provider_id, NEW.provider_name, NEW.provider_type, NEW.provider_base_url,
                     NEW.provider_model, NEW.provider_request_timeout_seconds,
                     NEW.provider_configuration
                FROM provider_defaults d
                INNER JOIN providers p ON p.id = d.effective_compaction_provider_id AND p.owner_user_id IS NULL
                WHERE d.owner_user_id IS NULL;
            END IF;
            RETURN NEW;
        END
        $function$ LANGUAGE plpgsql;
        DROP TRIGGER IF EXISTS conversation_compactions_snapshot_provider ON conversation_compactions;
        CREATE TRIGGER conversation_compactions_snapshot_provider BEFORE INSERT ON conversation_compactions
            FOR EACH ROW EXECUTE FUNCTION snapshot_compaction_provider();

        CREATE UNIQUE INDEX IF NOT EXISTS conversation_compactions_one_pending_idx
            ON conversation_compactions (conversation_id)
            WHERE status = 'pending';

        CREATE INDEX IF NOT EXISTS conversation_compactions_owner_conversation_order_idx
            ON conversation_compactions (owner_user_id, conversation_id, created_at, id);

        CREATE OR REPLACE FUNCTION harness_validate_compaction_parent()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF NEW.parent_compaction_id IS NOT NULL AND NOT EXISTS (
                SELECT 1
                FROM conversation_compactions parent
                WHERE parent.id = NEW.parent_compaction_id
                  AND parent.owner_user_id = NEW.owner_user_id
                  AND parent.conversation_id = NEW.conversation_id
                  AND parent.status = 'succeeded'
            ) THEN
                RAISE EXCEPTION 'parent compaction must be successful and belong to the same conversation'
                    USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END
        $function$;

        DROP TRIGGER IF EXISTS conversation_compactions_parent_valid
            ON conversation_compactions;
        CREATE TRIGGER conversation_compactions_parent_valid
            BEFORE INSERT OR UPDATE OF parent_compaction_id, owner_user_id, conversation_id
            ON conversation_compactions
            FOR EACH ROW
            EXECUTE FUNCTION harness_validate_compaction_parent();

        CREATE OR REPLACE FUNCTION harness_reject_successful_compaction_mutation()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF OLD.status = 'succeeded' THEN
                IF TG_OP = 'DELETE' AND NOT EXISTS (
                    SELECT 1 FROM conversations c
                    WHERE c.id = OLD.conversation_id
                      AND c.owner_user_id = OLD.owner_user_id
                ) THEN
                    RETURN OLD;
                END IF;
                RAISE EXCEPTION 'successful conversation compactions are immutable'
                    USING ERRCODE = '23000';
            END IF;
            IF TG_OP = 'DELETE' THEN
                RETURN OLD;
            END IF;
            RETURN NEW;
        END
        $function$;

        DROP TRIGGER IF EXISTS conversation_compactions_success_immutable
            ON conversation_compactions;
        CREATE TRIGGER conversation_compactions_success_immutable
            BEFORE UPDATE OR DELETE ON conversation_compactions
            FOR EACH ROW
            EXECUTE FUNCTION harness_reject_successful_compaction_mutation();

        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS active_compaction_id uuid;

        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'conversations'::regclass
                  AND conname = 'conversations_active_compaction_fkey'
            ) THEN
                ALTER TABLE conversations
                    ADD CONSTRAINT conversations_active_compaction_fkey
                    FOREIGN KEY (active_compaction_id, owner_user_id, id)
                    REFERENCES conversation_compactions (id, owner_user_id, conversation_id)
                    DEFERRABLE INITIALLY IMMEDIATE;
            END IF;
        END
        $migration$;


        CREATE OR REPLACE FUNCTION harness_validate_active_compaction()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF NEW.active_compaction_id IS NOT NULL AND NOT EXISTS (
                SELECT 1
                FROM conversation_compactions cc
                WHERE cc.id = NEW.active_compaction_id
                  AND cc.owner_user_id = NEW.owner_user_id
                  AND cc.conversation_id = NEW.id
                  AND cc.status = 'succeeded'
            ) THEN
                RAISE EXCEPTION 'active compaction must reference a successful compaction for the same conversation'
                    USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END
        $function$;

        DROP TRIGGER IF EXISTS conversations_active_compaction_valid
            ON conversations;
        CREATE CONSTRAINT TRIGGER conversations_active_compaction_valid
            AFTER INSERT OR UPDATE OF active_compaction_id, owner_user_id, id ON conversations
            DEFERRABLE INITIALLY IMMEDIATE
            FOR EACH ROW
            EXECUTE FUNCTION harness_validate_active_compaction();

        CREATE TABLE IF NOT EXISTS exec_jobs (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            originating_run_id uuid NOT NULL,
            tool_execution_id uuid NOT NULL UNIQUE REFERENCES tool_executions (id) ON DELETE CASCADE,
            command text NOT NULL CHECK (btrim(command) <> '' AND char_length(command) <= 16384),
            timeout_policy text NOT NULL DEFAULT 'default'
                CHECK (timeout_policy IN ('default', 'override', 'unlimited')),
            timeout_seconds integer NOT NULL DEFAULT 3600,
            steer_on_complete boolean NOT NULL DEFAULT false,
            status text NOT NULL CHECK (status IN (
                'queued', 'running', 'succeeded', 'failed', 'timed_out', 'cancelled',
                'execution_failed', 'interrupted')),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            started_at timestamp with time zone,
            completed_at timestamp with time zone,
            exit_code integer,
            error text CHECK (error IS NULL OR char_length(error) <= 1000),
            stdout_path text,
            stderr_path text,
            stdout_bytes bigint NOT NULL DEFAULT 0 CHECK (stdout_bytes >= 0),
            stderr_bytes bigint NOT NULL DEFAULT 0 CHECK (stderr_bytes >= 0),
            FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                REFERENCES conversations (id, owner_user_id, agent_id) ON DELETE CASCADE,
            FOREIGN KEY (originating_run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT exec_jobs_timeout_seconds_check
                CHECK ((timeout_policy = 'unlimited' AND timeout_seconds = -1)
                    OR (timeout_policy IN ('default', 'override')
                        AND timeout_seconds BETWEEN 1 AND 604800)),
            CONSTRAINT exec_jobs_lifecycle_check CHECK (
                (status = 'queued' AND started_at IS NULL AND completed_at IS NULL)
                OR (status = 'running' AND started_at IS NOT NULL AND completed_at IS NULL)
                OR (status NOT IN ('queued', 'running') AND completed_at IS NOT NULL)),
            CONSTRAINT exec_jobs_exit_check CHECK (
                (status IN ('succeeded', 'failed')) = (exit_code IS NOT NULL)),
            CONSTRAINT exec_jobs_zero_check CHECK (status <> 'succeeded' OR exit_code = 0),
            CONSTRAINT exec_jobs_nonzero_check CHECK (status <> 'failed' OR exit_code <> 0)
        );

        -- NULL predates or awaits worker settlement; false means completion/output is unknown.
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS output_drained boolean;
        -- Output drain is not proof that owned descendants stopped. Legacy
        -- uncertain dispatches require authenticated fenced runtime recovery.
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS process_settled_at timestamptz;
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS execution_runtime_instance_id uuid;
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS execution_runtime_generation bigint;
        -- The Pod the job was dispatched into. The two columns above are that runtime's own fence,
        -- whose counter advances at every reset inside one process.
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS execution_lifecycle_generation uuid;
        DO $exec_runtime_fence$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='exec_jobs'::regclass AND conname='exec_jobs_runtime_fence_check') THEN
                ALTER TABLE exec_jobs ADD CONSTRAINT exec_jobs_runtime_fence_check CHECK (
                    (execution_runtime_instance_id IS NULL) = (execution_runtime_generation IS NULL)
                    AND (execution_runtime_generation IS NULL OR execution_runtime_generation >= 0));
            END IF;
        END $exec_runtime_fence$;
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS learning_evidence jsonb;
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS learning_evidence_at timestamptz;
        CREATE INDEX IF NOT EXISTS exec_jobs_learning_pending_idx
            ON exec_jobs (completed_at, id)
            WHERE learning_evidence_at IS NULL AND status NOT IN ('queued','running');
        CREATE INDEX IF NOT EXISTS exec_jobs_learning_retention_idx
            ON exec_jobs (learning_evidence_at, id) WHERE learning_evidence IS NOT NULL;
        CREATE INDEX IF NOT EXISTS exec_jobs_claim_idx
            ON exec_jobs (created_at, id) WHERE status = 'queued';
        CREATE INDEX IF NOT EXISTS exec_jobs_conversation_idx
            ON exec_jobs (conversation_id, created_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS exec_jobs_unsettled_capacity_idx
            ON exec_jobs ((timeout_seconds=-1), owner_user_id)
            WHERE status='queued' OR (started_at IS NOT NULL AND process_settled_at IS NULL);
        CREATE INDEX IF NOT EXISTS exec_jobs_queued_lane_idx
            ON exec_jobs ((timeout_seconds=-1), created_at, id) WHERE status='queued';
        CREATE INDEX IF NOT EXISTS exec_jobs_owner_dispatch_idx
            ON exec_jobs (owner_user_id, (timeout_seconds=-1), started_at DESC, id DESC)
            WHERE started_at IS NOT NULL;
        CREATE INDEX IF NOT EXISTS exec_jobs_conversation_dispatch_idx
            ON exec_jobs (conversation_id, (timeout_seconds=-1), started_at DESC, id DESC)
            WHERE started_at IS NOT NULL;

        CREATE TABLE IF NOT EXISTS memory_maintenance_runs (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            kind text NOT NULL CHECK (kind IN ('dream', 'consolidate')),
            status text NOT NULL DEFAULT 'pending'
                CHECK (status IN ('pending', 'processing', 'succeeded', 'failed')),
            cutoff_at timestamp with time zone NOT NULL,
            provider_calls integer NOT NULL DEFAULT 0 CHECK (provider_calls >= 0),
            processed_count integer NOT NULL DEFAULT 0 CHECK (processed_count >= 0),
            skipped_count integer NOT NULL DEFAULT 0 CHECK (skipped_count >= 0),
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            locked_at timestamp with time zone,
            lease_id uuid,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 1000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamp with time zone,
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id, agent_id),
            CHECK ((status = 'processing') = (locked_at IS NOT NULL)),
            CHECK ((status = 'processing') = (lease_id IS NOT NULL)),
            CHECK ((status IN ('succeeded', 'failed')) = (completed_at IS NOT NULL)),
            CHECK (updated_at >= created_at)
        );

        CREATE INDEX IF NOT EXISTS memory_maintenance_runs_claim_idx
            ON memory_maintenance_runs (available_at, created_at, id)
            WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS memory_maintenance_runs_status_idx
            ON memory_maintenance_runs (owner_user_id, agent_id, kind, created_at DESC, id DESC);
        -- The claim's expired-lease branch (the pending branch uses memory_maintenance_runs_claim_idx).
        CREATE INDEX IF NOT EXISTS memory_maintenance_runs_lease_idx
            ON memory_maintenance_runs (locked_at) WHERE status = 'processing';

        CREATE TABLE IF NOT EXISTS memory_dream_receipts (
            source_message_id uuid NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            maintenance_run_id uuid NOT NULL,
            outcome text NOT NULL CHECK (outcome IN ('processed','unprocessable')),
            content_hash bytea NOT NULL CHECK (octet_length(content_hash) = 32),
            projection_version integer NOT NULL DEFAULT 3 CHECK (projection_version >= 1),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            -- Dreaming's stages each leave one receipt per message (schema 31: stages 1 and 2, DreamStagesSchema).
            stage smallint NOT NULL DEFAULT 1 CONSTRAINT memory_dream_receipts_stage_check CHECK (stage BETWEEN 1 AND 3),
            page_id uuid,
            PRIMARY KEY (source_message_id, stage),
            CONSTRAINT memory_dream_receipts_stage_page_check CHECK (stage=1 OR page_id IS NOT NULL),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (maintenance_run_id, owner_user_id, agent_id)
                REFERENCES memory_maintenance_runs (id, owner_user_id, agent_id) ON DELETE CASCADE
        );

        DO $$ BEGIN
            ALTER TABLE memory_write_candidates
                ADD CONSTRAINT memory_write_candidates_dream_run_fkey
                FOREIGN KEY (dream_maintenance_run_id)
                REFERENCES memory_maintenance_runs (id) ON DELETE SET NULL;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        CREATE INDEX IF NOT EXISTS memory_dream_receipts_scope_idx
            ON memory_dream_receipts (owner_user_id, agent_id, created_at, source_message_id);
        CREATE INDEX IF NOT EXISTS memory_write_candidates_dream_evidence_idx
            ON memory_write_candidates USING gin (evidence_message_ids)
            WHERE origin = 'dream';

        -- Dreaming is a durable, conversation-scoped pipeline of pages and stages (DreamStagesSchema).
        -- Schema 5 drops conversations_id_owner_agent_idx, a copy of conversations_id_owner_agent_key's index, unless a
        -- foreign key a database's history created is bound to it (pg_constraint.conindid): DROP INDEX would then fail
        -- the migration, and the copy is only redundant, so it stays there.
        DO $duplicate_index$
        DECLARE copy regclass := to_regclass(format('%I.conversations_id_owner_agent_idx', current_schema()));
        BEGIN
            IF copy IS NOT NULL AND NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conindid = copy) THEN
                EXECUTE format('DROP INDEX %s', copy);
            END IF;
        END $duplicate_index$;
        ALTER TABLE memory_maintenance_runs ADD COLUMN IF NOT EXISTS conversation_id uuid;
        DO $$ BEGIN
            ALTER TABLE memory_maintenance_runs
                ADD CONSTRAINT memory_maintenance_runs_conversation_fkey
                FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE memory_maintenance_runs
                ADD CONSTRAINT memory_maintenance_runs_conversation_scope_fkey
                FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                REFERENCES conversations (id, owner_user_id, agent_id) ON DELETE CASCADE;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        CREATE UNIQUE INDEX IF NOT EXISTS memory_maintenance_runs_active_dream_idx
            ON memory_maintenance_runs (owner_user_id, conversation_id)
            WHERE kind='dream' AND conversation_id IS NOT NULL
              AND status IN ('pending', 'processing');
        CREATE UNIQUE INDEX IF NOT EXISTS memory_maintenance_runs_active_consolidate_idx
            ON memory_maintenance_runs (owner_user_id, agent_id)
            WHERE kind='consolidate' AND status IN ('pending', 'processing');
        CREATE INDEX IF NOT EXISTS memory_maintenance_runs_dream_history_idx
            ON memory_maintenance_runs (
                owner_user_id, conversation_id, cutoff_at DESC, created_at DESC)
            WHERE kind='dream' AND conversation_id IS NOT NULL;

        -- Wiki revisions make consolidation snapshots independent of wall-clock
        -- precision and path changes. Every page mutation advances one monotonic
        -- per-agent revision, including deletion.
        CREATE TABLE IF NOT EXISTS agent_memory_wiki_state (
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            current_revision bigint NOT NULL DEFAULT 0 CHECK (current_revision >= 0),
            last_consolidated_revision bigint NOT NULL DEFAULT 0
                CHECK (last_consolidated_revision >= 0),
            last_full_sweep_at timestamp with time zone,
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (owner_user_id, agent_id),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            CHECK (last_consolidated_revision <= current_revision)
        );
        INSERT INTO agent_memory_wiki_state (owner_user_id, agent_id)
        SELECT owner_user_id, id FROM agents
        ON CONFLICT (owner_user_id, agent_id) DO NOTHING;

        ALTER TABLE agent_memory_wiki_pages ADD COLUMN IF NOT EXISTS revision bigint NOT NULL DEFAULT 0;
        DO $$ BEGIN
            ALTER TABLE agent_memory_wiki_pages
                ADD CONSTRAINT agent_memory_wiki_pages_revision_check CHECK (revision > 0);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        CREATE OR REPLACE FUNCTION harness_advance_wiki_revision()
        RETURNS trigger LANGUAGE plpgsql AS $function$
        DECLARE next_revision bigint;
        BEGIN
            IF TG_OP = 'DELETE' THEN
                UPDATE agent_memory_wiki_state
                SET current_revision=current_revision + 1,
                    updated_at=clock_timestamp()
                WHERE owner_user_id=OLD.owner_user_id AND agent_id=OLD.agent_id;
                RETURN OLD;
            END IF;
            INSERT INTO agent_memory_wiki_state (
                owner_user_id, agent_id, current_revision, updated_at)
            VALUES (NEW.owner_user_id, NEW.agent_id, 1, clock_timestamp())
            ON CONFLICT (owner_user_id, agent_id) DO UPDATE
            SET current_revision=agent_memory_wiki_state.current_revision + 1,
                updated_at=clock_timestamp()
            RETURNING current_revision INTO next_revision;
            NEW.revision := next_revision;
            RETURN NEW;
        END
        $function$;
        DROP TRIGGER IF EXISTS agent_memory_wiki_pages_revision_write
            ON agent_memory_wiki_pages;
        CREATE TRIGGER agent_memory_wiki_pages_revision_write
            BEFORE INSERT OR UPDATE ON agent_memory_wiki_pages
            FOR EACH ROW EXECUTE FUNCTION harness_advance_wiki_revision();
        DROP TRIGGER IF EXISTS agent_memory_wiki_pages_revision_delete
            ON agent_memory_wiki_pages;
        CREATE TRIGGER agent_memory_wiki_pages_revision_delete
            AFTER DELETE ON agent_memory_wiki_pages
            FOR EACH ROW EXECUTE FUNCTION harness_advance_wiki_revision();
        CREATE UNIQUE INDEX IF NOT EXISTS agent_memory_wiki_pages_scope_revision_unique_idx
            ON agent_memory_wiki_pages (owner_user_id, agent_id, revision);

        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS target_revision bigint;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS target_page_count integer NOT NULL DEFAULT 0;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS provider_call_limit integer NOT NULL DEFAULT 6;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS database_pages integer NOT NULL DEFAULT 0;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS candidate_count integer NOT NULL DEFAULT 0;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS ambiguous_count integer NOT NULL DEFAULT 0;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS chunk_count integer NOT NULL DEFAULT 0;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS consolidation_complete boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS embedding_unavailable boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE memory_maintenance_runs
            ADD COLUMN IF NOT EXISTS failed_embedding_profile_fingerprint bytea
                CHECK (failed_embedding_profile_fingerprint IS NULL
                    OR octet_length(failed_embedding_profile_fingerprint)=32);
        DO $$ BEGIN
            ALTER TABLE memory_maintenance_runs
                ADD CONSTRAINT memory_maintenance_runs_target_revision_check
                CHECK (target_revision IS NULL OR target_revision >= 0);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE memory_maintenance_runs
                ADD CONSTRAINT memory_maintenance_runs_target_page_count_check
                CHECK (target_page_count >= 0);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE memory_maintenance_runs
                ADD CONSTRAINT memory_maintenance_runs_provider_call_limit_check
                CHECK (provider_call_limit BETWEEN 6 AND 24);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE memory_maintenance_runs
                ADD CONSTRAINT memory_maintenance_runs_consolidation_counters_check
                CHECK (database_pages >= 0 AND candidate_count >= 0
                    AND ambiguous_count >= 0 AND chunk_count >= 0);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        -- This compact routing index is derived without a model call. Embeddings
        -- are optional and use the owner's existing provider-neutral embedding
        -- capability; full page content remains authoritative for every deletion.
        CREATE TABLE IF NOT EXISTS memory_consolidation_page_state (
            page_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            indexed_revision bigint NOT NULL CHECK (indexed_revision > 0),
            content_hash bytea NOT NULL CHECK (octet_length(content_hash)=32),
            normalized_hash bytea NOT NULL CHECK (octet_length(normalized_hash)=32),
            routing_text text NOT NULL CHECK (octet_length(routing_text) <= 65536),
            search_vector tsvector NOT NULL,
            embedding public.vector,
            embedding_provider text,
            embedding_model text,
            embedding_dimensions integer,
            embedding_revision bigint,
            last_reviewed_revision bigint NOT NULL DEFAULT 0
                CHECK (last_reviewed_revision >= 0),
            last_reviewed_at timestamp with time zone,
            chunk_offset integer NOT NULL DEFAULT 0 CHECK (chunk_offset >= 0),
            chunk_keep_page_id uuid,
            chunk_keep_revision bigint,
            chunk_snapshot_revision bigint,
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (page_id, owner_user_id, agent_id)
                REFERENCES agent_memory_wiki_pages (id, owner_user_id, agent_id)
                ON DELETE CASCADE,
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS memory_consolidation_page_state_review_idx
            ON memory_consolidation_page_state (
                owner_user_id, agent_id, last_reviewed_at, indexed_revision, page_id);
        CREATE INDEX IF NOT EXISTS memory_consolidation_page_state_hash_idx
            ON memory_consolidation_page_state (
                owner_user_id, agent_id, normalized_hash, page_id);
        CREATE INDEX IF NOT EXISTS memory_consolidation_page_state_search_idx
            ON memory_consolidation_page_state USING gin (search_vector);


        -- Created in its schema-4 shape; DreamStagesSchema.SchemaSql converts it to its two stages (schema 31).
        CREATE TABLE IF NOT EXISTS memory_dream_pages (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            current_stage smallint NOT NULL DEFAULT 1 CHECK (current_stage BETWEEN 1 AND 3),
            stage_item_cursor integer NOT NULL DEFAULT 0 CHECK (stage_item_cursor >= 0),
            stage_character_offset integer NOT NULL DEFAULT 0 CHECK (stage_character_offset >= 0),
            stage_one_completed_at timestamp with time zone,
            stage_two_completed_at timestamp with time zone,
            stage_three_completed_at timestamp with time zone,
            available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                REFERENCES conversations (id, owner_user_id, agent_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id, agent_id),
            CHECK (updated_at >= created_at),
            CHECK (stage_two_completed_at IS NULL OR stage_one_completed_at IS NOT NULL),
            CHECK (stage_three_completed_at IS NULL OR stage_two_completed_at IS NOT NULL),
            CONSTRAINT memory_dream_pages_stage_state_check CHECK (
                (current_stage=1 AND stage_one_completed_at IS NULL
                    AND stage_two_completed_at IS NULL AND stage_three_completed_at IS NULL)
                OR (current_stage=2 AND stage_one_completed_at IS NOT NULL
                    AND stage_two_completed_at IS NULL AND stage_three_completed_at IS NULL)
                OR (current_stage=3 AND stage_one_completed_at IS NOT NULL
                    AND stage_two_completed_at IS NOT NULL))
        );
        -- A chunk whose decision stayed invalid is halved for bounded retries (by message count until schema 44,
        -- whose step replaces this column with stage_chunk_tokens: once that exists the count column is not added
        -- again, so a migration of a schema-44 database neither re-adds nor re-drops it).
        DO $$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='memory_dream_pages'::regclass
                    AND attname='stage_chunk_tokens' AND NOT attisdropped) THEN
                ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS stage_chunk_limit integer;
                BEGIN
                    ALTER TABLE memory_dream_pages ADD CONSTRAINT memory_dream_pages_stage_chunk_limit_check
                        CHECK (stage_chunk_limit IS NULL OR stage_chunk_limit > 0);
                EXCEPTION WHEN duplicate_object THEN NULL; END;
            END IF;
        END $$;
        -- A rejected range is tagged by stage so rolling back to an older image
        -- may leave metadata behind without constraining its stage/cursor writes.
        -- New code ignores stale tags and clears them on its next progress write.
        ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS stage_retry_stage smallint;
        ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS stage_retry_until_item integer;
        DO $$ BEGIN
            ALTER TABLE memory_dream_pages ADD CONSTRAINT memory_dream_pages_stage_retry_check
                CHECK ((stage_retry_stage IS NULL) = (stage_retry_until_item IS NULL)
                    AND (stage_retry_stage IS NULL
                        OR (stage_retry_stage BETWEEN 1 AND 2 AND stage_retry_until_item > 0)));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        -- The open-page indexes follow completed_at (DreamStagesSchema.SchemaSql).
        CREATE INDEX IF NOT EXISTS memory_dream_pages_scope_idx
            ON memory_dream_pages (
                owner_user_id, agent_id, conversation_id, created_at, id);

        CREATE TABLE IF NOT EXISTS memory_dream_page_messages (
            page_id uuid NOT NULL REFERENCES memory_dream_pages (id) ON DELETE CASCADE,
            ordinal integer NOT NULL CHECK (ordinal >= 0),
            source_message_id uuid NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
            PRIMARY KEY (page_id, ordinal),
            UNIQUE (page_id, source_message_id),
            UNIQUE (source_message_id)
        );

        DO $$ BEGIN
            ALTER TABLE memory_dream_receipts
                ADD CONSTRAINT memory_dream_receipts_page_scope_fkey
                FOREIGN KEY (page_id, owner_user_id, agent_id)
                REFERENCES memory_dream_pages (id, owner_user_id, agent_id)
                ON DELETE CASCADE;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE memory_dream_receipts
                ADD CONSTRAINT memory_dream_receipts_page_message_fkey
                FOREIGN KEY (page_id, source_message_id)
                REFERENCES memory_dream_page_messages (page_id, source_message_id)
                ON DELETE CASCADE;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        CREATE INDEX IF NOT EXISTS memory_dream_receipts_stage_scope_idx
            ON memory_dream_receipts (
                owner_user_id, agent_id, stage, created_at, source_message_id);
        -- The run FKs' actions (run retention, conversation and agent deletion cascades) and the
        -- retention predicate look receipts and candidates up by run.
        CREATE INDEX IF NOT EXISTS memory_dream_receipts_run_idx
            ON memory_dream_receipts (maintenance_run_id);

        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS dream_page_id uuid;
        DO $$ BEGIN
            ALTER TABLE memory_write_candidates
                ADD CONSTRAINT memory_write_candidates_dream_page_fkey
                FOREIGN KEY (dream_page_id) REFERENCES memory_dream_pages (id) ON DELETE SET NULL;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_dream_page_origin_check
                CHECK (origin='dream' OR dream_page_id IS NULL);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        -- memory_write_candidates_dream_page_idx follows schema 31 (DreamStagesSchema.SchemaSql).
        CREATE INDEX IF NOT EXISTS memory_write_candidates_dream_run_idx
            ON memory_write_candidates (dream_maintenance_run_id)
            WHERE dream_maintenance_run_id IS NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS memory_write_candidates_active_dream_page_content_idx
            ON memory_write_candidates (
                owner_user_id, agent_id, origin, action, content_hash, dream_page_id)
            WHERE status IN ('pending', 'processing')
              AND origin='dream' AND dream_page_id IS NOT NULL;

        CREATE OR REPLACE FUNCTION harness_discard_uncurated_dream_page_candidates()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        BEGIN
            INSERT INTO memory_index_jobs (source_message_id, memory_id)
            SELECT item.source_message_id, retirement.memory_id
            FROM memory_dream_page_messages item
            JOIN memory_index_retirements retirement
              ON retirement.source_message_id=item.source_message_id
            WHERE item.page_id=OLD.id
            ON CONFLICT (source_message_id) DO UPDATE
            SET available_at=clock_timestamp(),
                memory_id=COALESCE(memory_index_jobs.memory_id, EXCLUDED.memory_id),
                locked_at=NULL, lease_id=NULL, last_error=NULL,
                updated_at=clock_timestamp();
            DELETE FROM memory_index_retirements retirement
            USING memory_dream_page_messages item
            WHERE item.page_id=OLD.id
              AND retirement.source_message_id=item.source_message_id;
            DELETE FROM memory_write_candidates candidate
            WHERE candidate.dream_page_id=OLD.id
              AND candidate.status IN ('pending', 'processing', 'failed');
            RETURN OLD;
        END
        $function$;

        DROP TRIGGER IF EXISTS memory_dream_pages_discard_uncurated_candidates
            ON memory_dream_pages;
        CREATE TRIGGER memory_dream_pages_discard_uncurated_candidates
        BEFORE DELETE ON memory_dream_pages
        FOR EACH ROW EXECUTE FUNCTION harness_discard_uncurated_dream_page_candidates();

        -- Content and evidence projection changes invalidate the whole frozen page.
        -- Successfully curated candidates remain as audit history; uncurated or
        -- failed work is discarded so stale evidence cannot reach or block the wiki.
        CREATE OR REPLACE FUNCTION harness_enqueue_memory_index()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF TG_OP='UPDATE'
               AND NEW.content IS NOT DISTINCT FROM OLD.content
               AND NEW.role IS NOT DISTINCT FROM OLD.role
               AND NEW.conversation_id IS NOT DISTINCT FROM OLD.conversation_id
               AND NEW.owner_user_id IS NOT DISTINCT FROM OLD.owner_user_id THEN
                RETURN NEW;
            END IF;
            DELETE FROM memory_dream_pages page
            WHERE EXISTS (
                SELECT 1 FROM memory_dream_page_messages item
                WHERE item.page_id=page.id AND item.source_message_id=NEW.id);
            DELETE FROM memory_dream_receipts
            WHERE source_message_id = NEW.id;
            IF NEW.role IN ('user', 'assistant') THEN
                INSERT INTO memory_index_jobs (source_message_id, memory_id)
                SELECT NEW.id, COALESCE(
                    (SELECT memory_id FROM agent_memories WHERE source_message_id=NEW.id),
                    (SELECT memory_id FROM memory_index_retirements WHERE source_message_id=NEW.id))
                ON CONFLICT (source_message_id) DO UPDATE
                SET available_at = clock_timestamp(),
                    memory_id = COALESCE(memory_index_jobs.memory_id, EXCLUDED.memory_id),
                    locked_at = NULL, lease_id = NULL, last_error = NULL,
                    updated_at = clock_timestamp();
                DELETE FROM memory_index_retirements
                WHERE source_message_id = NEW.id;
            END IF;
            RETURN NEW;
        END
        $function$;

        DROP TRIGGER IF EXISTS messages_enqueue_memory_index ON messages;
        CREATE TRIGGER messages_enqueue_memory_index
        AFTER INSERT OR UPDATE OF content, role, conversation_id, owner_user_id ON messages
        FOR EACH ROW EXECUTE FUNCTION harness_enqueue_memory_index();

        CREATE OR REPLACE FUNCTION harness_invalidate_deleted_message_dream()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        BEGIN
            DELETE FROM memory_dream_pages page
            WHERE EXISTS (
                SELECT 1 FROM memory_dream_page_messages item
                WHERE item.page_id=page.id AND item.source_message_id=OLD.id);
            RETURN OLD;
        END
        $function$;

        DROP TRIGGER IF EXISTS messages_invalidate_deleted_dream ON messages;
        CREATE TRIGGER messages_invalidate_deleted_dream
        BEFORE DELETE ON messages
        FOR EACH ROW EXECUTE FUNCTION harness_invalidate_deleted_message_dream();

        -- A retired vector is a reconstructible cold-tier cache entry, not a
        -- deletion of its canonical message or curated wiki knowledge.
        CREATE TABLE IF NOT EXISTS memory_index_retirements (
            source_message_id uuid PRIMARY KEY REFERENCES messages (id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            memory_id uuid NOT NULL,
            retired_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            reason text NOT NULL CHECK (reason IN ('dreamed_and_consolidated')),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS memory_index_retirements_memory_id_idx
            ON memory_index_retirements (memory_id);
        CREATE INDEX IF NOT EXISTS memory_index_retirements_scope_idx
            ON memory_index_retirements (owner_user_id, agent_id, retired_at, source_message_id);

        -- External-channel configuration is deliberately separate from transport
        -- inbox/outbox state. A connection is instance configuration (spec 10.1); its
        -- creator is an audit attribute. Native identifiers are opaque, and display
        -- names never participate in routing or authorization.
        CREATE TABLE IF NOT EXISTS channel_accounts (
            id uuid PRIMARY KEY,
            state_namespace uuid NOT NULL DEFAULT gen_random_uuid(),
            created_by_user_id uuid REFERENCES users (id) ON DELETE SET NULL,
            connection_generation bigint NOT NULL DEFAULT 1 CHECK (connection_generation >= 1),
            native_identity text,
            retired_at timestamp with time zone,
            name text NOT NULL CHECK (
                name = btrim(name) AND char_length(name) BETWEEN 1 AND 100),
            type text NOT NULL CHECK (
                type = btrim(type) AND char_length(type) BETWEEN 1 AND 100),
            configuration jsonb NOT NULL DEFAULT '{}'::jsonb CHECK (
                jsonb_typeof(configuration) = 'object'
                AND octet_length(configuration::text) <= 65536),
            authentication_state text NOT NULL CHECK (
                authentication_state IN (
                    'not_required', 'unconfigured', 'authenticated', 'invalid')),
            authentication_display_name text CHECK (
                authentication_display_name IS NULL OR (
                    authentication_display_name = btrim(authentication_display_name)
                    AND char_length(authentication_display_name) BETWEEN 1 AND 500)),
            voice_follow_target_user_id text,
            CONSTRAINT channel_accounts_voice_follow_target_user_id_check CHECK (
                voice_follow_target_user_id IS NULL OR (
                    voice_follow_target_user_id = btrim(voice_follow_target_user_id)
                    AND char_length(voice_follow_target_user_id) BETWEEN 1 AND 500)),
            enabled boolean NOT NULL DEFAULT FALSE,
            revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            CHECK (updated_at >= created_at),
            CHECK (NOT enabled OR authentication_state IN ('not_required', 'authenticated')),
            CONSTRAINT channel_accounts_retired_check CHECK (retired_at IS NULL OR NOT enabled)
        );

        CREATE INDEX IF NOT EXISTS channel_accounts_name_idx
            ON channel_accounts (name, id) WHERE retired_at IS NULL;

        CREATE TABLE IF NOT EXISTS channel_bindings (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            account_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            display_name text NOT NULL CHECK (
                display_name = btrim(display_name)
                AND char_length(display_name) BETWEEN 1 AND 200),
            conversation_kind text NOT NULL CHECK (
                conversation_kind IN ('direct', 'group')),
            native_scope_id text CHECK (
                native_scope_id IS NULL OR (
                    native_scope_id = btrim(native_scope_id)
                    AND char_length(native_scope_id) BETWEEN 1 AND 500)),
            native_conversation_id text NOT NULL CHECK (
                native_conversation_id = btrim(native_conversation_id)
                AND char_length(native_conversation_id) BETWEEN 1 AND 500),
            native_thread_id text CHECK (
                native_thread_id IS NULL OR (
                    native_thread_id = btrim(native_thread_id)
                    AND char_length(native_thread_id) BETWEEN 1 AND 500)),
            routing_mode text NOT NULL DEFAULT 'single' CHECK (
                routing_mode IN ('single', 'subconversation')),
            channel_mode text NOT NULL DEFAULT 'text' CHECK (
                channel_mode IN ('text', 'voice')),
            require_agent_name boolean NOT NULL DEFAULT FALSE,
            multi_user boolean NOT NULL DEFAULT FALSE,
            show_thinking boolean NOT NULL DEFAULT TRUE,
            show_token_usage boolean NOT NULL DEFAULT TRUE,
            enabled boolean NOT NULL DEFAULT TRUE,
            revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (account_id) REFERENCES channel_accounts (id),
            FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                REFERENCES conversations (id, owner_user_id, agent_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id),
            UNIQUE (conversation_id),
            CONSTRAINT channel_bindings_require_agent_name_voice_check CHECK (
                NOT require_agent_name OR channel_mode = 'voice'),
            CONSTRAINT channel_bindings_multi_user_group_check CHECK (
                NOT multi_user OR conversation_kind = 'group'),
            CHECK (updated_at >= created_at)
        );

        -- One binding per exact native address across the instance, whoever owns it (spec 10.2).
        CREATE UNIQUE INDEX IF NOT EXISTS channel_bindings_native_address_idx
            ON channel_bindings (
                account_id, native_scope_id,
                native_conversation_id, native_thread_id)
            NULLS NOT DISTINCT;
        CREATE INDEX IF NOT EXISTS channel_bindings_owner_account_idx
            ON channel_bindings (owner_user_id, account_id, display_name, id);

        -- The route generation advances when a route closes or changes (ChannelRouteSchema), so
        -- work admitted under an earlier one can never adopt this route's owner or destination.
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS route_generation bigint NOT NULL DEFAULT 1;
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS route_generation_started_at timestamp with time zone
                NOT NULL DEFAULT clock_timestamp();
        -- Why the system disabled this binding; only the owner's own re-enable clears it (spec 10.3).
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS suspended_reason text;
        DO $$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_suspension_check
                CHECK (suspended_reason IS NULL OR (NOT enabled AND suspended_reason IN (
                    'owner_ineligible', 'connection_deleted', 'connection_identity_changed')));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS native_available boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS native_availability_reason text;
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS native_observed_at timestamp with time zone;
        DO $$ BEGIN
            ALTER TABLE channel_bindings
                ADD CONSTRAINT channel_bindings_native_availability_check CHECK (
                    (native_available AND native_availability_reason IS NULL)
                    OR (NOT native_available
                        AND native_availability_reason IS NOT NULL
                        AND char_length(native_availability_reason) BETWEEN 1 AND 100));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_voice_shape_check
                CHECK (channel_mode <> 'voice' OR (
                    conversation_kind = 'group'
                    AND routing_mode = 'single'
                    AND native_scope_id IS NOT NULL
                    AND native_thread_id IS NULL));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        -- Coding bindings (docs/channels.md#coding-bindings): every conversation the
        -- binding creates codes in this project. The owner-consistent foreign key to
        -- projects belongs to the projects module (CodingSchema), which refuses
        -- deleting a project that a binding still targets.
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS project_id uuid;
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS attach_diff boolean NOT NULL DEFAULT FALSE;
        DO $$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_project_shape_check
                CHECK ((project_id IS NULL OR channel_mode = 'text')
                    AND (NOT attach_diff OR project_id IS NOT NULL));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        CREATE INDEX IF NOT EXISTS channel_bindings_project_idx
            ON channel_bindings (project_id) WHERE project_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS channel_bindings_enabled_account_idx
            ON channel_bindings (account_id, owner_user_id, id)
            WHERE enabled;
        CREATE INDEX IF NOT EXISTS channel_bindings_forum_runtime_idx
            ON channel_bindings (account_id, owner_user_id, id)
            WHERE enabled AND native_available
              AND channel_mode='text' AND conversation_kind='group'
              AND routing_mode='subconversation'
              AND native_scope_id IS NOT NULL AND native_thread_id IS NULL;
        CREATE INDEX IF NOT EXISTS channel_bindings_voice_runtime_idx
            ON channel_bindings (account_id, owner_user_id, id)
            WHERE enabled AND native_available
              AND channel_mode='voice' AND conversation_kind='group'
              AND routing_mode='single'
              AND native_scope_id IS NOT NULL AND native_thread_id IS NULL;

        -- Dynamic child routes are used by forum posts, topics, and equivalent
        -- provider-native containers. The binding conversation remains the
        -- provider/model/thinking template; each observed child owns its transcript.
        CREATE TABLE IF NOT EXISTS channel_binding_subconversations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            binding_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            native_subconversation_id text NOT NULL CHECK (
                native_subconversation_id = btrim(native_subconversation_id)
                AND char_length(native_subconversation_id) BETWEEN 1 AND 500),
            conversation_id uuid NOT NULL,
            revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (binding_id, owner_user_id)
                REFERENCES channel_bindings (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                REFERENCES conversations (id, owner_user_id, agent_id) ON DELETE CASCADE,
            UNIQUE (owner_user_id, binding_id, native_subconversation_id),
            UNIQUE (conversation_id),
            CHECK (updated_at >= created_at)
        );

        CREATE INDEX IF NOT EXISTS channel_binding_subconversations_binding_idx
            ON channel_binding_subconversations (
                owner_user_id, binding_id, updated_at DESC, id);
        ALTER TABLE channel_binding_subconversations
            ADD COLUMN IF NOT EXISTS native_available boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE channel_binding_subconversations
            ADD COLUMN IF NOT EXISTS native_availability_reason text;
        ALTER TABLE channel_binding_subconversations
            ADD COLUMN IF NOT EXISTS native_observed_at timestamp with time zone;
        DO $$ BEGIN
            ALTER TABLE channel_binding_subconversations
                ADD CONSTRAINT channel_binding_subconversations_native_availability_check
                CHECK ((native_available AND native_availability_reason IS NULL)
                       OR (NOT native_available
                           AND native_availability_reason IS NOT NULL
                           AND char_length(native_availability_reason)
                               BETWEEN 1 AND 100));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        CREATE TABLE IF NOT EXISTS channel_allowed_users (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            binding_id uuid NOT NULL,
            native_user_id text NOT NULL CHECK (
                native_user_id = btrim(native_user_id)
                AND char_length(native_user_id) BETWEEN 1 AND 500),
            display_name text CHECK (
                display_name IS NULL OR (
                    display_name = btrim(display_name)
                    AND char_length(display_name) BETWEEN 1 AND 500)),
            enabled boolean NOT NULL DEFAULT TRUE,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (binding_id, owner_user_id)
                REFERENCES channel_bindings (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id),
            UNIQUE (owner_user_id, binding_id, native_user_id),
            CHECK (updated_at >= created_at)
        );

        CREATE INDEX IF NOT EXISTS channel_allowed_users_binding_idx
            ON channel_allowed_users (owner_user_id, binding_id, native_user_id);
        CREATE INDEX IF NOT EXISTS channel_allowed_users_enabled_binding_idx
            ON channel_allowed_users (binding_id, owner_user_id, id)
            WHERE enabled;

        -- One durable receipt per adapter/management command makes conversation
        -- rotation idempotent across retries and restarts. Conversation IDs remain
        -- intentionally non-FK audit facts so old conversations may later be deleted.
        CREATE TABLE IF NOT EXISTS channel_conversation_rotations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            binding_id uuid NOT NULL,
            origin text NOT NULL CHECK (origin IN ('inbound', 'management')),
            request_key text NOT NULL CHECK (
                request_key = btrim(request_key)
                AND char_length(request_key) BETWEEN 1 AND 500),
            requested_by_native_user_id text CHECK (
                requested_by_native_user_id IS NULL OR (
                    requested_by_native_user_id = btrim(requested_by_native_user_id)
                    AND char_length(requested_by_native_user_id) BETWEEN 1 AND 500)),
            expected_binding_revision bigint CHECK (
                expected_binding_revision IS NULL OR expected_binding_revision >= 0),
            account_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            previous_conversation_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            binding_revision bigint NOT NULL CHECK (binding_revision >= 1),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (binding_id, owner_user_id)
                REFERENCES channel_bindings (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (owner_user_id, binding_id, origin, request_key),
            CHECK (
                (origin = 'inbound'
                 AND requested_by_native_user_id IS NOT NULL
                 AND expected_binding_revision IS NULL)
                OR
                (origin = 'management'
                 AND requested_by_native_user_id IS NULL
                 AND expected_binding_revision IS NOT NULL))
        );

        CREATE INDEX IF NOT EXISTS channel_conversation_rotations_binding_time_idx
            ON channel_conversation_rotations (
                owner_user_id, binding_id, created_at, id);

        -- Adapter processes write immutable, idempotent receipts before Core
        -- performs authorization or creates a run. This preserves the provider
        -- firehose boundary and makes process/database restarts safe.
        CREATE TABLE IF NOT EXISTS channel_inbound_events (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            account_id uuid NOT NULL,
            event_key text NOT NULL CHECK (
                event_key = btrim(event_key)
                AND char_length(event_key) BETWEEN 1 AND 500),
            kind text NOT NULL CHECK (kind IN ('message', 'command')),
            command_name text,
            conversation_kind text NOT NULL CHECK (
                conversation_kind IN ('direct', 'group')),
            native_scope_id text CHECK (
                native_scope_id IS NULL OR char_length(native_scope_id) BETWEEN 1 AND 500),
            native_conversation_id text NOT NULL CHECK (
                char_length(native_conversation_id) BETWEEN 1 AND 500),
            native_thread_id text CHECK (
                native_thread_id IS NULL OR char_length(native_thread_id) BETWEEN 1 AND 500),
            native_user_id text NOT NULL CHECK (
                char_length(native_user_id) BETWEEN 1 AND 500),
            native_user_display_name text CHECK (
                native_user_display_name IS NULL
                OR char_length(native_user_display_name) BETWEEN 1 AND 500),
            native_message_id text NOT NULL CHECK (
                char_length(native_message_id) BETWEEN 1 AND 500),
            native_group_id text CHECK (
                native_group_id IS NULL OR char_length(native_group_id) BETWEEN 1 AND 500),
            content text CHECK (
                content IS NULL OR char_length(content) BETWEEN 1 AND 20000),
            occurred_at timestamp with time zone,
            channel_mode text NOT NULL DEFAULT 'text' CHECK (
                channel_mode IN ('text', 'voice')),
            status text NOT NULL DEFAULT 'received' CHECK (
                status IN ('received', 'processing', 'admitted', 'ignored', 'failed')),
            disposition text CHECK (
                disposition IS NULL OR char_length(disposition) BETWEEN 1 AND 100),
            binding_id uuid,
            conversation_id uuid,
            run_id uuid,
            attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            lease_until timestamp with time zone,
            error text CHECK (error IS NULL OR char_length(error) <= 1000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (account_id) REFERENCES channel_accounts (id),
            UNIQUE (account_id, event_key),
            CHECK ((kind = 'message' AND (content IS NOT NULL OR status = 'ignored'))
                   OR kind = 'command'),
            CHECK (updated_at >= created_at)
        );

        -- Immutable lineage of an admitted event (spec 10.3): the private row carries what its
        -- global receipt maps it to. NULL is only historical terminal rows without a route.
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS route_generation bigint;
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS connection_generation bigint;
        -- Channel commands are one generic kind resolved by the command registry:
        -- adapters translate provider-native command syntax into a command name and
        -- its optional single argument (content) before durable ingress.
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS payload_pruned_at timestamp with time zone;
        -- The final kind and content checks are compiled on an empty copy of the table and compared
        -- with the installed, validated ones. Only a database without that exact pair (a fresh table,
        -- legacy kinds, an older definition) migrates; otherwise a restart does not revalidate every
        -- row under an exclusive lock.
        CREATE TEMPORARY TABLE expected_inbound_event_checks (LIKE channel_inbound_events) ON COMMIT DROP;
        ALTER TABLE expected_inbound_event_checks
            ADD CONSTRAINT kind_check CHECK (kind IN ('message', 'command')),
            ADD CONSTRAINT content_by_kind_check CHECK (
                (kind = 'message' AND command_name IS NULL
                 AND (content IS NOT NULL OR status = 'ignored' OR payload_pruned_at IS NOT NULL))
                OR (kind = 'command' AND command_name ~ '^[a-z0-9][a-z0-9_-]{0,31}$'
                    AND (content IS NULL OR char_length(content) BETWEEN 1 AND 500)));
        DO $inbound_kind$
        DECLARE
            expected record;
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_inbound_events'::regclass
                    AND conname='channel_inbound_events_check')
               OR (SELECT count(*) FROM pg_constraint installed
                   JOIN pg_constraint wanted ON wanted.conrelid='expected_inbound_event_checks'::regclass
                    AND installed.conname='channel_inbound_events_' || wanted.conname
                    AND pg_get_constraintdef(installed.oid)=pg_get_constraintdef(wanted.oid)
                   WHERE installed.conrelid='channel_inbound_events'::regclass
                     AND installed.contype='c' AND installed.convalidated) <> 2 THEN
                ALTER TABLE channel_inbound_events
                    DROP CONSTRAINT IF EXISTS channel_inbound_events_kind_check;
                ALTER TABLE channel_inbound_events
                    DROP CONSTRAINT IF EXISTS channel_inbound_events_check;
                ALTER TABLE channel_inbound_events
                    DROP CONSTRAINT IF EXISTS channel_inbound_events_content_by_kind_check;
                -- Before the generic kind each command was its own kind (/new was start_fresh,
                -- /stop arrived as cancel). Rows of those kinds, including unprocessed ones,
                -- become command rows with the same name.
                UPDATE channel_inbound_events
                SET command_name=CASE kind WHEN 'start_fresh' THEN 'new' ELSE kind END,
                    kind='command'
                WHERE kind IN ('start_fresh', 'cancel', 'status', 'model', 'think', 'help');
                FOR expected IN SELECT conname, pg_get_constraintdef(oid) AS definition FROM pg_constraint
                    WHERE conrelid='expected_inbound_event_checks'::regclass ORDER BY conname DESC
                LOOP
                    EXECUTE format('ALTER TABLE channel_inbound_events ADD CONSTRAINT %I %s',
                        'channel_inbound_events_' || expected.conname, expected.definition);
                END LOOP;
            END IF;
        END
        $inbound_kind$;
        DO $$ BEGIN
            ALTER TABLE channel_inbound_events
                ADD CONSTRAINT channel_inbound_events_pruned_payload_check CHECK (
                    payload_pruned_at IS NULL OR (
                        kind='message' AND status IN ('admitted', 'ignored') AND content IS NULL));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS activity_reaction_cleanup_required boolean
                NOT NULL DEFAULT FALSE;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_reply_message_id text;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_reply_user_id text;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_reply_occurred_at timestamp with time zone;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_reply_content text;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_mentions jsonb NOT NULL DEFAULT '[]'::jsonb;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_attachments jsonb NOT NULL DEFAULT '[]'::jsonb;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS turn_revision integer NOT NULL DEFAULT 0
                CHECK (turn_revision >= 0);
        -- The sender label decided when the event was first projected into model input
        -- (ChannelSenderLabel): NULL is not yet projected, '' is projected without a label
        -- (the binding was not multi-user then), otherwise the sanitized name. Replay,
        -- steering and edits reuse it, so a later binding toggle never changes it.
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS sender_label text;
        -- A label is a visible name, followed by the username when the two differ
        -- (ChannelSenderLabel.MaximumLabelLength).
        DO $$ BEGIN
            ALTER TABLE channel_inbound_events
                ADD CONSTRAINT channel_inbound_events_sender_label_check CHECK (
                    sender_label IS NULL OR char_length(sender_label) <= {{ChannelLabelLengthSql}});
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        -- The sender's stable handle (for Cloak the username), as the adapter sent it with
        -- the visible name; ChannelSenderLabel shows it when the two differ.
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_user_name text;
        DO $$ BEGIN
            ALTER TABLE channel_inbound_events
                ADD CONSTRAINT channel_inbound_events_native_user_name_check CHECK (
                    native_user_name IS NULL OR char_length(native_user_name) BETWEEN 1 AND 500);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        -- A native reply's author by visible name (docs/channels.md#replies-to-earlier-messages):
        -- the name the adapter sent, and the decision made when the event was first projected
        -- (ChannelReplyLabel): NULL is not yet projected, or projected before reply names
        -- existed (the earlier ID-based header); '' is an unknown author; otherwise the name.
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_reply_user_display_name text;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS reply_label text;
        -- The replied-to author's username (ChannelSenderLabel.Named): a reply label is a visible
        -- name followed by the username when the two differ (ChannelSenderLabel.MaximumLabelLength).
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_reply_user_name text;
        DO $$ BEGIN
            ALTER TABLE channel_inbound_events
                ADD CONSTRAINT channel_inbound_events_reply_names_check CHECK (
                    (native_reply_user_display_name IS NULL
                     OR native_reply_message_id IS NOT NULL
                        AND char_length(native_reply_user_display_name) BETWEEN 1 AND 500)
                    AND (native_reply_user_name IS NULL
                         OR native_reply_message_id IS NOT NULL
                            AND char_length(native_reply_user_name) BETWEEN 1 AND 500)
                    AND (reply_label IS NULL
                         OR native_reply_message_id IS NOT NULL AND char_length(reply_label) <= {{ChannelLabelLengthSql}}));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE channel_inbound_events
                ADD CONSTRAINT channel_inbound_events_native_metadata_check CHECK (
                    jsonb_typeof(native_mentions)='array'
                    AND jsonb_array_length(native_mentions) <= 100
                    AND octet_length(native_mentions::text) <= 65536
                    AND jsonb_typeof(native_attachments)='array'
                    AND jsonb_array_length(native_attachments) <= 8
                    AND octet_length(native_attachments::text) <= 65536
                    AND ((native_reply_message_id IS NULL
                          AND native_reply_user_id IS NULL
                          AND native_reply_occurred_at IS NULL
                          AND native_reply_content IS NULL)
                         OR (kind='message'
                             AND native_reply_message_id IS NOT NULL
                             AND native_reply_user_id IS NOT NULL
                             AND char_length(native_reply_message_id) BETWEEN 1 AND 500
                             AND char_length(native_reply_user_id) BETWEEN 1 AND 500
                             AND (native_reply_content IS NULL
                                  OR char_length(native_reply_content) BETWEEN 1 AND 4000))));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        CREATE INDEX IF NOT EXISTS channel_inbound_events_work_idx
            ON channel_inbound_events (available_at, created_at, id)
            WHERE status IN ('received', 'processing');
        CREATE INDEX IF NOT EXISTS channel_inbound_events_native_route_order_idx
            ON channel_inbound_events (
                owner_user_id, account_id, native_scope_id, native_conversation_id,
                native_thread_id, created_at, id)
            WHERE kind='message' AND status IN ('received','processing');
        CREATE INDEX IF NOT EXISTS channel_inbound_events_run_idx
            ON channel_inbound_events (run_id) WHERE run_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS channel_inbound_events_payload_cleanup_idx
            ON channel_inbound_events (created_at, id)
            WHERE content IS NOT NULL AND status IN ('admitted', 'ignored')
              AND activity_reaction_cleanup_required=FALSE;
        -- The Channels page counts an account's unsettled and failed events on every poll;
        -- settled rows are kept, so only these may be visited (ChannelManagementEndpoints).
        CREATE INDEX IF NOT EXISTS channel_inbound_events_account_attention_idx
            ON channel_inbound_events (owner_user_id, account_id, status)
            WHERE status IN ('received', 'processing', 'failed');

        -- Backfill and index channel provenance after inbound events exist. These
        -- are intentionally soft references: deleting a channel account must not
        -- delete or block deletion of the user's durable conversation history.
        UPDATE runs r
        SET channel_origin_event_id=e.id
        FROM channel_inbound_events e
        WHERE e.run_id=r.id
          AND e.owner_user_id=r.owner_user_id
          AND r.channel_origin_event_id IS NULL;

        UPDATE conversation_wakes wake
        SET channel_origin_event_id=origin.channel_origin_event_id
        FROM (
            SELECT wake_source.id AS wake_id,
                   CASE wake_source.kind
                       WHEN 'timer' THEN timer_run.channel_origin_event_id
                       WHEN 'exec_job' THEN job_run.channel_origin_event_id
                   END AS channel_origin_event_id
            FROM conversation_wakes wake_source
            LEFT JOIN tool_executions timer
              ON wake_source.kind='timer' AND timer.id=wake_source.source_id
            LEFT JOIN runs timer_run ON timer_run.id=timer.run_id
            LEFT JOIN exec_jobs job
              ON wake_source.kind='exec_job' AND job.id=wake_source.source_id
            LEFT JOIN runs job_run ON job_run.id=job.originating_run_id
        ) origin
        WHERE wake.id=origin.wake_id
          AND wake.channel_origin_event_id IS NULL
          AND origin.channel_origin_event_id IS NOT NULL;

        CREATE INDEX IF NOT EXISTS runs_channel_origin_event_idx
            ON runs (channel_origin_event_id, created_at, id)
            WHERE channel_origin_event_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS runs_channel_failure_projection_idx
            ON runs (
                (COALESCE(completed_at, created_at)),
                channel_origin_event_id, owner_user_id, id)
            WHERE status='failed' AND channel_origin_event_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS conversation_wakes_channel_origin_due_idx
            ON conversation_wakes (
                conversation_id, channel_origin_event_id, wake_at, created_at, id)
            WHERE delivered_at IS NULL;

        -- Whether a conversation is a multi-user channel conversation now: its binding, or
        -- the binding whose sub-conversation it is, has multi_user set (both conversation
        -- columns are UNIQUE). A subagent child is never bound, so it is never one. A run
        -- records the answer when it is claimed (runs.multi_user_channel, RunWorker.ClaimAsync)
        -- so its system prompt stays the same for the whole run (MultiUserChannel.LoadAsync).
        CREATE OR REPLACE FUNCTION harness_multi_user_conversation(p_owner uuid, p_conversation uuid)
            RETURNS boolean LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(
                (SELECT b.multi_user FROM channel_bindings b
                 WHERE b.conversation_id=p_conversation AND b.owner_user_id=p_owner),
                (SELECT b.multi_user FROM channel_binding_subconversations sc
                 INNER JOIN channel_bindings b
                   ON b.id=sc.binding_id AND b.owner_user_id=sc.owner_user_id
                 WHERE sc.conversation_id=p_conversation AND sc.owner_user_id=p_owner),
                FALSE)
        $body$;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS multi_user_channel boolean;

        -- Edit/delete hooks carry no trusted author. Core correlates them to an
        -- immutable original receipt and records the exact lifecycle decision.
        -- Correlation is historical input identity, not a foreign key: pruning a
        -- completed tool must not erase an inbound receipt or make an old card current.
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS question_id uuid;

        CREATE TABLE IF NOT EXISTS channel_message_mutations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            account_id uuid NOT NULL,
            event_key text NOT NULL CHECK (
                event_key=btrim(event_key)
                AND char_length(event_key) BETWEEN 1 AND 500),
            kind text NOT NULL CHECK (kind IN ('edit','delete')),
            native_message_id text NOT NULL CHECK (
                char_length(native_message_id) BETWEEN 1 AND 500),
            native_scope_id text CHECK (
                native_scope_id IS NULL
                OR char_length(native_scope_id) BETWEEN 1 AND 500),
            native_conversation_id text NOT NULL CHECK (
                char_length(native_conversation_id) BETWEEN 1 AND 500),
            content text CHECK (
                content IS NULL OR char_length(content) BETWEEN 1 AND 20000),
            attachments jsonb NOT NULL DEFAULT '[]'::jsonb CONSTRAINT channel_message_mutations_attachments_check CHECK (
                jsonb_typeof(attachments)='array'
                AND jsonb_array_length(attachments) <= 8
                AND octet_length(attachments::text) <= 65536
                AND (kind='edit' OR jsonb_array_length(attachments)=0)),
            source_event_id uuid REFERENCES channel_inbound_events (id)
                ON DELETE SET NULL,
            run_id uuid,
            status text NOT NULL DEFAULT 'received' CHECK (
                status IN ('received','applied','ignored','failed')),
            disposition text CHECK (
                disposition IS NULL OR char_length(disposition) BETWEEN 1 AND 100),
            error text CHECK (error IS NULL OR char_length(error) <= 1000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (account_id) REFERENCES channel_accounts (id),
            UNIQUE (account_id, event_key),
            CHECK ((kind='edit' AND content IS NOT NULL)
                   OR (kind='delete' AND content IS NULL)),
            CHECK (updated_at >= created_at)
        );

        CREATE INDEX IF NOT EXISTS channel_message_mutations_source_idx
            ON channel_message_mutations (source_event_id, created_at, id)
            WHERE source_event_id IS NOT NULL;
        -- Retention removes one owner's terminal mutations at a time (StorageGovernance).
        CREATE INDEX IF NOT EXISTS channel_message_mutations_owner_cleanup_idx
            ON channel_message_mutations (owner_user_id, created_at, id)
            WHERE status IN ('applied','ignored');

        -- A queued row means Core has committed the exact plaintext that should
        -- cross the adapter boundary. "indeterminate" is deliberately terminal:
        -- Only a provider persistence receipt permits terminal "sent" status;
        -- a local write or an acknowledgement timeout is not delivery proof.
        CREATE TABLE IF NOT EXISTS channel_outbox (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            account_id uuid NOT NULL,
            source_event_id uuid NOT NULL
                REFERENCES channel_inbound_events (id) ON DELETE CASCADE,
            source_run_id uuid REFERENCES runs (id) ON DELETE CASCADE,
            source_message_id uuid REFERENCES messages (id) ON DELETE SET NULL,
            source_run_sequence integer,
            conversation_kind text NOT NULL CHECK (
                conversation_kind IN ('direct', 'group')),
            native_scope_id text,
            native_conversation_id text NOT NULL,
            native_thread_id text,
            native_target_user_id text,
            native_group_id text,
            content text NOT NULL CHECK (char_length(content) BETWEEN 1 AND 1048576),
            status text NOT NULL DEFAULT 'queued' CHECK (
                status IN ('queued', 'sending', 'sent', 'indeterminate', 'rejected', 'failed')),
            external_message_id text CHECK (
                external_message_id IS NULL OR char_length(external_message_id) BETWEEN 1 AND 500),
            attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            lease_until timestamp with time zone,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 1000),
            rejection_code integer,
            rejection_attribution text CHECK (
                rejection_attribution IS NULL
                OR rejection_attribution IN ('exact', 'best_effort')),
            dispatched_at timestamp with time zone,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (account_id) REFERENCES channel_accounts (id),
            CONSTRAINT channel_outbox_topology_check CHECK (
                (conversation_kind = 'group' AND native_target_user_id IS NULL)
                OR (conversation_kind = 'direct'
                    AND native_target_user_id IS NOT NULL)),
            CONSTRAINT channel_outbox_source_run_sequence_check CHECK (
                (source_run_sequence IS NULL OR source_run_sequence >= 0)
                AND (source_run_sequence IS NULL OR source_run_id IS NOT NULL)
                AND (source_message_id IS NULL
                     OR source_run_sequence IS NOT NULL))
        );

        ALTER TABLE channel_outbox
            ADD COLUMN IF NOT EXISTS presentation jsonb;
        ALTER TABLE channel_outbox
            ADD COLUMN IF NOT EXISTS presentation_pending boolean NOT NULL DEFAULT false;
        -- A file the presentation step generated for this delivery (a coding turn's
        -- bounded .diff); stored with the row so a retry sends the same bytes.
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS generated_file_name text;
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS generated_file_media_type text;
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS generated_file bytea;
        -- The MCP request for input this delivery presents (ChannelMcpElicitations), with its
        -- presentation stored up front; replies are matched to it. Historical correlation of a
        -- request whose row may be gone, not a foreign key.
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS source_elicitation_id uuid;
        DO $$ BEGIN
            ALTER TABLE channel_outbox ADD CONSTRAINT channel_outbox_source_elicitation_check
                CHECK (source_elicitation_id IS NULL
                    OR (source_run_id IS NULL AND presentation IS NOT NULL AND NOT presentation_pending));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        -- Retirement of a presented question card once its request is no longer pending
        -- (ChannelMcpElicitationCardWorker): settled when retired, unrecoverable or out of attempts.
        -- Schema 66 (PendingUserQuestionStore.SchemaSql) allows it for the card of an ask_user question too.
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS elicitation_retired_at timestamp with time zone;
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS elicitation_retirement_attempts integer NOT NULL DEFAULT 0;
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS elicitation_retirement_error text;
        DO $$ BEGIN
            ALTER TABLE channel_outbox ADD CONSTRAINT channel_outbox_elicitation_retirement_check
                CHECK (elicitation_retirement_attempts >= 0
                    AND (elicitation_retirement_error IS NULL OR char_length(elicitation_retirement_error) <= 1000)
                    AND (source_elicitation_id IS NOT NULL OR (elicitation_retired_at IS NULL
                        AND elicitation_retirement_attempts = 0 AND elicitation_retirement_error IS NULL)));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE channel_outbox ADD CONSTRAINT channel_outbox_generated_file_check
                CHECK ((generated_file_name IS NULL) = (generated_file IS NULL)
                    AND (generated_file_name IS NULL) = (generated_file_media_type IS NULL)
                    AND (generated_file_name IS NULL OR (
                        generated_file_name ~ '^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$'
                        AND generated_file_media_type ~ '^[a-z]+/[a-z0-9.+-]{1,100}$'
                        AND octet_length(generated_file) BETWEEN 1 AND 1048576)));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'channel_outbox'::regclass
                  AND conname = 'channel_outbox_presentation_check'
            ) THEN
                ALTER TABLE channel_outbox
                    ADD CONSTRAINT channel_outbox_presentation_check CHECK (
                        (presentation IS NULL OR
                            (jsonb_typeof(presentation)='object'
                             AND octet_length(presentation::text) <= 65536))
                        AND NOT (presentation_pending
                                 AND presentation IS NOT NULL));
            END IF;
        END
        $migration$;
        -- One reply per event; a run's origin event also carries its MCP requests for input.
        CREATE UNIQUE INDEX IF NOT EXISTS channel_outbox_source_event_reply_idx
            ON channel_outbox (source_event_id)
            WHERE source_run_id IS NULL AND source_elicitation_id IS NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS channel_outbox_source_elicitation_idx
            ON channel_outbox (source_elicitation_id)
            WHERE source_elicitation_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS channel_outbox_elicitation_address_idx
            ON channel_outbox (owner_user_id, account_id, native_conversation_id)
            WHERE source_elicitation_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS channel_outbox_elicitation_retirement_idx
            ON channel_outbox (created_at, id)
            WHERE source_elicitation_id IS NOT NULL AND elicitation_retired_at IS NULL AND status = 'sent'
              AND presentation->>'kind' = 'question';
        CREATE UNIQUE INDEX IF NOT EXISTS channel_outbox_source_run_sequence_idx
            ON channel_outbox (source_run_id, source_run_sequence)
            WHERE source_run_id IS NOT NULL AND source_run_sequence IS NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS channel_outbox_source_run_failure_idx
            ON channel_outbox (source_run_id)
            WHERE source_run_id IS NOT NULL AND source_run_sequence IS NULL;

        CREATE INDEX IF NOT EXISTS channel_outbox_work_idx
            ON channel_outbox (available_at, created_at, id)
            WHERE status IN ('queued', 'sending');
        CREATE INDEX IF NOT EXISTS channel_outbox_presentation_work_idx
            ON channel_outbox (
                available_at, created_at, source_run_sequence, id)
            WHERE status='queued' AND presentation_pending;
        CREATE INDEX IF NOT EXISTS channel_outbox_sending_lease_idx
            ON channel_outbox (lease_until, id)
            WHERE status='sending';
        -- Per-account failure counts of the Channels page (queued/sending use the route index).
        CREATE INDEX IF NOT EXISTS channel_outbox_account_attention_idx
            ON channel_outbox (owner_user_id, account_id, status)
            WHERE status IN ('indeterminate', 'rejected', 'failed');
        -- The referencing side of four foreign keys into runs and messages, for their per-row actions: without them a
        -- deleted run or message scans the whole outbox or wake table (all owners), about 9 ms per run of a conversation
        -- deletion at 24,000 outbox rows. source_run_id's other two
        -- indexes are partial on source_run_sequence, which the key's query does not imply.
        CREATE INDEX IF NOT EXISTS channel_outbox_source_run_idx
            ON channel_outbox (source_run_id) WHERE source_run_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS channel_outbox_source_message_idx
            ON channel_outbox (source_message_id) WHERE source_message_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS conversation_wakes_delivered_run_idx
            ON conversation_wakes (delivered_run_id) WHERE delivered_run_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS conversation_wakes_steering_run_idx
            ON conversation_wakes (steering_run_id) WHERE steering_run_id IS NOT NULL;
        -- Immutable lineage copied from the source event at insert (ChannelRouteSchema).
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS binding_id uuid;
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS route_generation bigint;
        ALTER TABLE channel_outbox ADD COLUMN IF NOT EXISTS connection_generation bigint;
        -- Message-granular projection is intentionally cut over from the instant
        -- this migration first runs. Without a durable watermark an upgraded
        -- installation would replay every historical intermediate assistant
        -- message into its native channels.
        CREATE TABLE IF NOT EXISTS channel_projection_checkpoints (
            projection text PRIMARY KEY CHECK (
                projection=btrim(projection)
                AND char_length(projection) BETWEEN 1 AND 100),
            started_at timestamp with time zone NOT NULL
                DEFAULT clock_timestamp()
        );
        INSERT INTO channel_projection_checkpoints (projection)
        VALUES ('assistant_messages_v1')
        ON CONFLICT DO NOTHING;

        CREATE OR REPLACE FUNCTION harness_project_channel_assistant_message()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $projection$
        DECLARE
            message_run_sequence integer;
        BEGIN
            -- Read this migration-added field structurally so the trigger remains
            -- inert if an older schema is being reconstructed before rebootstrap.
            message_run_sequence := (to_jsonb(NEW)->>'run_sequence')::integer;
            IF NEW.role <> 'assistant' OR NEW.run_id IS NULL
               OR message_run_sequence IS NULL THEN
                RETURN NEW;
            END IF;

            INSERT INTO channel_outbox (
                id, owner_user_id, account_id, source_event_id, source_run_id,
                source_message_id, source_run_sequence, conversation_kind,
                native_scope_id, native_conversation_id, native_thread_id,
                native_target_user_id, native_group_id, content,
                presentation_pending, available_at, created_at)
            SELECT gen_random_uuid(), e.owner_user_id, e.account_id, e.id, r.id,
                   NEW.id, message_run_sequence, e.conversation_kind,
                   e.native_scope_id, e.native_conversation_id, e.native_thread_id,
                   CASE WHEN e.conversation_kind='direct'
                        THEN e.native_user_id ELSE NULL END,
                   e.native_group_id, NEW.content, TRUE,
                   NEW.created_at, NEW.created_at
            FROM runs r
            INNER JOIN channel_inbound_events e
              ON e.id=r.channel_origin_event_id
             AND e.owner_user_id=r.owner_user_id
            INNER JOIN channel_projection_checkpoints c
              ON c.projection='assistant_messages_v1'
             AND NEW.created_at >= c.started_at
            WHERE r.id=NEW.run_id AND r.owner_user_id=NEW.owner_user_id
              AND e.status='admitted' AND e.kind='message'
              AND e.channel_mode='text'
            ON CONFLICT DO NOTHING;
            RETURN NEW;
        END
        $projection$;

        DROP TRIGGER IF EXISTS channel_assistant_message_projected ON messages;
        CREATE TRIGGER channel_assistant_message_projected
        AFTER INSERT ON messages
        FOR EACH ROW
        EXECUTE FUNCTION harness_project_channel_assistant_message();

        -- Voice responses use a separate delivery ledger: text sends and audible
        -- playback have different topology and indeterminate-delivery semantics.
        CREATE TABLE IF NOT EXISTS channel_voice_outbox (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            account_id uuid NOT NULL,
            binding_id uuid NOT NULL,
            source_event_id uuid NOT NULL
                REFERENCES channel_inbound_events (id) ON DELETE CASCADE,
            source_run_id uuid REFERENCES runs (id) ON DELETE CASCADE,
            native_scope_id text NOT NULL,
            native_conversation_id text NOT NULL,
            content text NOT NULL CHECK (char_length(content) BETWEEN 1 AND 1048576),
            status text NOT NULL DEFAULT 'queued' CHECK (
                status IN ('queued','playing','played','skipped','indeterminate')),
            attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            lease_until timestamp with time zone,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 1000),
            completed_at timestamp with time zone,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (account_id) REFERENCES channel_accounts (id),
            CHECK (updated_at >= created_at),
            CHECK (completed_at IS NULL OR completed_at >= created_at)
        );

        -- Immutable lineage copied from the source event at insert (ChannelRouteSchema). The
        -- binding is a soft reference: closing it fences a queued reply, it does not erase the row.
        ALTER TABLE channel_voice_outbox ADD COLUMN IF NOT EXISTS route_generation bigint;
        ALTER TABLE channel_voice_outbox ADD COLUMN IF NOT EXISTS connection_generation bigint;
        CREATE UNIQUE INDEX IF NOT EXISTS channel_voice_outbox_source_event_notice_idx
            ON channel_voice_outbox (source_event_id)
            WHERE source_run_id IS NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS channel_voice_outbox_source_run_idx
            ON channel_voice_outbox (source_run_id)
            WHERE source_run_id IS NOT NULL;

        CREATE INDEX IF NOT EXISTS channel_voice_outbox_work_idx
            ON channel_voice_outbox (created_at, id)
            WHERE status IN ('queued','playing');

        CREATE TABLE IF NOT EXISTS channel_delivery_attempts (
            id uuid PRIMARY KEY,
            outbox_id uuid NOT NULL REFERENCES channel_outbox (id) ON DELETE CASCADE,
            attempt_number integer NOT NULL CHECK (attempt_number >= 1),
            outcome text NOT NULL CHECK (
                outcome IN ('sending', 'sent', 'retryable', 'indeterminate', 'rejected', 'failed')),
            error text CHECK (error IS NULL OR char_length(error) <= 1000),
            rejection_code integer,
            started_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamp with time zone,
            UNIQUE (outbox_id, attempt_number),
            CHECK (completed_at IS NULL OR completed_at >= started_at)
        );

        CREATE TABLE IF NOT EXISTS channel_account_runtime (
            account_id uuid PRIMARY KEY REFERENCES channel_accounts (id) ON DELETE CASCADE,
            status text NOT NULL CHECK (
                status IN ('stopped', 'starting', 'ready', 'reconnecting', 'error')),
            bot_id text,
            bot_display_name text,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 1000),
            connected_at timestamp with time zone,
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );

        -- Provider topology firehoses are normalized into a small durable queue.
        -- Applying one event only changes native route availability; configured
        -- bindings and canonical conversations remain recoverable. An event describes the
        -- connection, not an owner, and holds only opaque native IDs: the row is its own global
        -- receipt, and applying it visits each owner with a route on the connection.
        CREATE TABLE IF NOT EXISTS channel_topology_events (
            id uuid PRIMARY KEY,
            account_id uuid NOT NULL,
            event_key text NOT NULL CHECK (
                event_key=btrim(event_key) AND char_length(event_key) BETWEEN 1 AND 500),
            kind text NOT NULL CHECK (kind IN (
                'scope_available','scope_changed','scope_unavailable',
                'conversation_available','conversation_changed','conversation_unavailable',
                'subconversation_available','subconversation_changed',
                'subconversation_unavailable','group_changed')),
            native_scope_id text CHECK (
                native_scope_id IS NULL OR char_length(native_scope_id) BETWEEN 1 AND 500),
            native_conversation_id text CHECK (
                native_conversation_id IS NULL
                OR char_length(native_conversation_id) BETWEEN 1 AND 500),
            native_subconversation_id text CHECK (
                native_subconversation_id IS NULL
                OR char_length(native_subconversation_id) BETWEEN 1 AND 500),
            native_group_id text CHECK (
                native_group_id IS NULL OR char_length(native_group_id) BETWEEN 1 AND 500),
            status text NOT NULL DEFAULT 'received' CHECK (
                status IN ('received','processing','applied','failed')),
            attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            lease_until timestamp with time zone,
            error text CHECK (error IS NULL OR char_length(error) <= 1000),
            occurred_at timestamp with time zone NOT NULL,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (account_id) REFERENCES channel_accounts (id),
            UNIQUE (account_id, event_key),
            CHECK (updated_at >= created_at)
        );
        DO $$ BEGIN
            ALTER TABLE channel_topology_events
                ADD CONSTRAINT channel_topology_events_shape_check CHECK (
                    (kind LIKE 'scope\_%' ESCAPE '\'
                     AND native_scope_id IS NOT NULL
                     AND native_conversation_id IS NULL
                     AND native_subconversation_id IS NULL
                     AND native_group_id IS NULL)
                    OR (kind LIKE 'conversation\_%' ESCAPE '\'
                        AND native_scope_id IS NOT NULL
                        AND native_conversation_id IS NOT NULL
                        AND native_subconversation_id IS NULL
                        AND native_group_id IS NULL)
                    OR (kind LIKE 'subconversation\_%' ESCAPE '\'
                        AND native_scope_id IS NOT NULL
                        AND native_conversation_id IS NOT NULL
                        AND native_subconversation_id IS NOT NULL
                        AND native_group_id IS NULL)
                    OR (kind='group_changed'
                        AND native_scope_id IS NOT NULL
                        AND native_conversation_id IS NULL
                        AND native_subconversation_id IS NULL
                        AND native_group_id IS NOT NULL));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        CREATE INDEX IF NOT EXISTS channel_topology_events_work_idx
            ON channel_topology_events (available_at, created_at, id)
            WHERE status IN ('received','processing');
        CREATE INDEX IF NOT EXISTS channel_topology_events_account_failed_idx
            ON channel_topology_events (account_id)
            WHERE status='failed';

        CREATE TABLE IF NOT EXISTS tool_media_previews (
            tool_execution_id uuid PRIMARY KEY REFERENCES tool_executions (id) ON DELETE CASCADE,
            media_type text NOT NULL CHECK (media_type IN (
                'image/png', 'image/jpeg', 'image/webp', 'video/mp4', 'video/x-matroska', 'audio/wav')),
            content bytea NOT NULL CHECK (octet_length(content) BETWEEN 1 AND 26214400),
            sha256 bytea NOT NULL CHECK (octet_length(sha256) = 32)
        );

        CREATE TABLE IF NOT EXISTS message_attachments (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL REFERENCES agents (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL REFERENCES conversations (id) ON DELETE CASCADE,
            message_id uuid REFERENCES messages (id) ON DELETE CASCADE,
            ordinal integer,
            original_file_name text NOT NULL CHECK (
                original_file_name = btrim(original_file_name)
                AND char_length(original_file_name) BETWEEN 1 AND 255),
            kind text NOT NULL DEFAULT 'file'
                CONSTRAINT message_attachments_kind_check
                CHECK (kind IN ('file', 'image', 'video', 'audio')),
            media_type text CHECK (
                media_type IS NULL OR char_length(media_type) BETWEEN 1 AND 200),
            byte_length bigint NOT NULL,
            sha256 bytea NOT NULL CHECK (octet_length(sha256) = 32),
            content bytea NOT NULL CHECK (octet_length(content) = byte_length),
            workspace_relative_path text NOT NULL CHECK (
                workspace_relative_path = btrim(workspace_relative_path)
                AND char_length(workspace_relative_path) BETWEEN 1 AND 500),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            attached_at timestamp with time zone,
            CHECK ((message_id IS NULL AND ordinal IS NULL AND attached_at IS NULL)
                OR (message_id IS NOT NULL AND ordinal IS NOT NULL
                    AND ordinal >= 0 AND attached_at IS NOT NULL)),
            UNIQUE (message_id, ordinal)
        );

        -- The file bound is a trigger, not a CHECK: a release that predates the media ceiling refuses to
        -- start on a size CHECK it does not recognize, and rolling back to one has to work. A trigger stays
        -- in place harmlessly under it, and that release adds its own smaller CHECK, which is removed here
        -- on the way forward. Adding that CHECK fails, and so does its startup, while a row exceeds it; the
        -- runbook has those dealt with first (deploy/kubernetes/sites/home/README.md). Compare parser-owned expressions, not guessed deparser text: only a known
        -- former bound may be replaced, and independent limits remain intact.
        CREATE TEMPORARY TABLE expected_attachment_file_checks (
            byte_length bigint,
            content bytea,
            CONSTRAINT expected_attachment_legacy_bytes_check
                CHECK (byte_length BETWEEN 0 AND 10485760),
            CONSTRAINT expected_attachment_previous_bytes_check
                CHECK (byte_length BETWEEN 0 AND 26214400),
            CONSTRAINT expected_attachment_ceiling_bytes_check
                CHECK (byte_length BETWEEN 0 AND {{AttachmentFileBytesSql}}),
            CONSTRAINT expected_attachment_content_check
                CHECK (octet_length(content) = byte_length)
        ) ON COMMIT DROP;
        DO $attachment_file_bound$
        DECLARE
            actual record;
            former_expressions text[];
            content_expression text;
            independent_constraint text;
            size_columns smallint[];
        BEGIN
            SELECT array_agg(pg_get_expr(conbin,conrelid)) INTO STRICT former_expressions
            FROM pg_constraint WHERE conrelid='pg_temp.expected_attachment_file_checks'::regclass
                AND conname IN ('expected_attachment_legacy_bytes_check','expected_attachment_previous_bytes_check','expected_attachment_ceiling_bytes_check');
            SELECT pg_get_expr(conbin,conrelid) INTO STRICT content_expression
            FROM pg_constraint WHERE conrelid='pg_temp.expected_attachment_file_checks'::regclass
                AND conname='expected_attachment_content_check';
            SELECT array_agg(attnum) INTO size_columns FROM pg_attribute
            WHERE attrelid='message_attachments'::regclass AND NOT attisdropped
                AND attname IN ('byte_length','content');
            SELECT oid,contype,pg_get_expr(conbin,conrelid) AS expression,convalidated,connoinherit
            INTO actual FROM pg_constraint
            WHERE conrelid='message_attachments'::regclass
                AND conname='message_attachments_byte_length_check';
            SELECT conname INTO independent_constraint FROM pg_constraint
            WHERE conrelid='message_attachments'::regclass AND contype='c'
                AND conkey && size_columns
                AND conname<>'message_attachments_byte_length_check'
                AND conname<>'message_attachments_content_holder_check' -- Which row holds the bytes (ConversationBranchSchema), not how many.
                AND pg_get_expr(conbin,conrelid) <> content_expression
            ORDER BY conname LIMIT 1;
            IF independent_constraint IS NOT NULL THEN
                RAISE EXCEPTION 'message_attachments has an unrecognized size-related constraint: %; reconcile it with the configured file limit before starting Harness',
                    independent_constraint USING ERRCODE='23514';
            END IF;
            IF actual.oid IS NOT NULL THEN
                IF actual.contype='c' AND NOT actual.connoinherit AND actual.expression = ANY (former_expressions) THEN
                    ALTER TABLE message_attachments DROP CONSTRAINT message_attachments_byte_length_check;
                ELSE
                    RAISE EXCEPTION 'message_attachments has an unrecognized file-size constraint; reconcile it with the configured file limit before starting Harness'
                        USING ERRCODE='23514';
                END IF;
            END IF;
        END $attachment_file_bound$;
        CREATE OR REPLACE FUNCTION harness_message_attachment_within_ceiling()
        RETURNS trigger LANGUAGE plpgsql AS $attachment_ceiling$
        BEGIN
            IF NEW.byte_length NOT BETWEEN 0 AND {{AttachmentFileBytesSql}} THEN
                RAISE EXCEPTION 'message_attachments.byte_length is outside the file bound' USING ERRCODE='23514';
            END IF;
            RETURN NEW;
        END $attachment_ceiling$;
        DROP TRIGGER IF EXISTS message_attachments_within_ceiling ON message_attachments;
        CREATE TRIGGER message_attachments_within_ceiling
            BEFORE INSERT OR UPDATE OF byte_length ON message_attachments
            FOR EACH ROW EXECUTE FUNCTION harness_message_attachment_within_ceiling();
        CREATE INDEX IF NOT EXISTS message_attachments_conversation_idx
            ON message_attachments (owner_user_id, conversation_id, created_at, id);
        -- Retention removes one owner's abandoned staged files at a time (StorageGovernance).
        CREATE INDEX IF NOT EXISTS message_attachments_owner_staged_idx
            ON message_attachments (owner_user_id, created_at, id) WHERE message_id IS NULL;
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid='message_attachments'::regclass
                  AND conname='message_attachments_conversation_scope_fkey') THEN
                ALTER TABLE message_attachments
                    ADD CONSTRAINT message_attachments_conversation_scope_fkey
                    FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                    REFERENCES conversations (id, owner_user_id, agent_id)
                    ON DELETE CASCADE;
            END IF;
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid='message_attachments'::regclass
                  AND conname='message_attachments_message_scope_fkey') THEN
                ALTER TABLE message_attachments
                    ADD CONSTRAINT message_attachments_message_scope_fkey
                    FOREIGN KEY (message_id, owner_user_id, conversation_id)
                    REFERENCES messages (id, owner_user_id, conversation_id)
                    ON DELETE CASCADE;
            END IF;
        END
        $migration$;
        ALTER TABLE message_attachments
            ADD COLUMN IF NOT EXISTS source_channel_event_id uuid;
        ALTER TABLE message_attachments
            ADD COLUMN IF NOT EXISTS native_source_attachment_id text;
        ALTER TABLE message_attachments
            ADD COLUMN IF NOT EXISTS source_tool_execution_id uuid;
        DO $$ BEGIN
            ALTER TABLE message_attachments
                ADD CONSTRAINT message_attachments_channel_source_fkey
                FOREIGN KEY (source_channel_event_id)
                REFERENCES channel_inbound_events (id) ON DELETE SET NULL;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        ALTER TABLE message_attachments
            DROP CONSTRAINT IF EXISTS message_attachments_channel_source_check;
        ALTER TABLE message_attachments
            ADD CONSTRAINT message_attachments_channel_source_check CHECK (
                {{AttachmentProvenance.ChannelSource}});
        ALTER TABLE message_attachments
            DROP CONSTRAINT IF EXISTS message_attachments_source_kind_check;
        ALTER TABLE message_attachments
            ADD CONSTRAINT message_attachments_source_kind_check CHECK (
                {{AttachmentProvenance.SourceKind}});
        CREATE UNIQUE INDEX IF NOT EXISTS message_attachments_channel_source_idx
            ON message_attachments (
                owner_user_id, source_channel_event_id, native_source_attachment_id)
            WHERE source_channel_event_id IS NOT NULL;
        DO $$ BEGIN
            ALTER TABLE message_attachments
                ADD CONSTRAINT message_attachments_tool_source_fkey
                FOREIGN KEY (source_tool_execution_id)
                REFERENCES tool_executions (id) ON DELETE SET NULL;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        CREATE UNIQUE INDEX IF NOT EXISTS message_attachments_tool_source_idx
            ON message_attachments (source_tool_execution_id)
            WHERE source_tool_execution_id IS NOT NULL;


        CREATE OR REPLACE FUNCTION harness_enqueue_attachment_memory_index()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        DECLARE
            source_id uuid;
        BEGIN
            IF TG_OP='UPDATE'
               AND ROW(NEW.message_id, NEW.ordinal, NEW.original_file_name, NEW.kind,
                       NEW.media_type, NEW.byte_length, NEW.sha256, NEW.content)
                   IS NOT DISTINCT FROM
                   ROW(OLD.message_id, OLD.ordinal, OLD.original_file_name, OLD.kind,
                       OLD.media_type, OLD.byte_length, OLD.sha256, OLD.content) THEN
                RETURN NEW;
            END IF;
            source_id := CASE WHEN TG_OP='DELETE' THEN OLD.message_id ELSE NEW.message_id END;
            IF source_id IS NOT NULL THEN
                DELETE FROM memory_dream_pages page
                WHERE EXISTS (
                    SELECT 1 FROM memory_dream_page_messages item
                    WHERE item.page_id=page.id AND item.source_message_id=source_id);
                DELETE FROM memory_dream_receipts
                WHERE source_message_id = source_id;
                INSERT INTO memory_index_jobs (source_message_id, memory_id)
                SELECT source_id, COALESCE(
                    (SELECT memory_id FROM agent_memories WHERE source_message_id=source_id),
                    (SELECT memory_id FROM memory_index_retirements WHERE source_message_id=source_id))
                WHERE EXISTS (SELECT 1 FROM messages WHERE id = source_id)
                ON CONFLICT (source_message_id) DO UPDATE
                SET available_at = clock_timestamp(),
                    memory_id = COALESCE(memory_index_jobs.memory_id, EXCLUDED.memory_id),
                    locked_at = NULL, lease_id = NULL,
                    last_error = NULL, updated_at = clock_timestamp();
                DELETE FROM memory_index_retirements
                WHERE source_message_id = source_id;
            END IF;
            IF TG_OP = 'UPDATE' AND OLD.message_id IS NOT NULL
               AND OLD.message_id IS DISTINCT FROM NEW.message_id THEN
                DELETE FROM memory_dream_pages page
                WHERE EXISTS (
                    SELECT 1 FROM memory_dream_page_messages item
                    WHERE item.page_id=page.id AND item.source_message_id=OLD.message_id);
                DELETE FROM memory_dream_receipts
                WHERE source_message_id = OLD.message_id;
                INSERT INTO memory_index_jobs (source_message_id, memory_id)
                SELECT OLD.message_id, COALESCE(
                    (SELECT memory_id FROM agent_memories WHERE source_message_id=OLD.message_id),
                    (SELECT memory_id FROM memory_index_retirements WHERE source_message_id=OLD.message_id))
                WHERE EXISTS (SELECT 1 FROM messages WHERE id = OLD.message_id)
                ON CONFLICT (source_message_id) DO UPDATE
                SET available_at = clock_timestamp(),
                    memory_id = COALESCE(memory_index_jobs.memory_id, EXCLUDED.memory_id),
                    locked_at = NULL, lease_id = NULL,
                    last_error = NULL, updated_at = clock_timestamp();
                DELETE FROM memory_index_retirements
                WHERE source_message_id = OLD.message_id;
            END IF;
            RETURN COALESCE(NEW, OLD);
        END
        $function$;

        DROP TRIGGER IF EXISTS message_attachments_enqueue_memory_index ON message_attachments;
        CREATE TRIGGER message_attachments_enqueue_memory_index
        AFTER INSERT OR UPDATE OF message_id, ordinal, original_file_name, kind, media_type,
            byte_length, sha256, content OR DELETE ON message_attachments
        FOR EACH ROW EXECUTE FUNCTION harness_enqueue_attachment_memory_index();

        -- Questions are interaction state, not merely a projection of the newest run: one row for each unanswered
        -- ask_user call, which no other turn removes (PendingUserQuestionStore). channel_answers holds the answers a
        -- channel has collected for a call of several questions, one element per question so far, null for a skipped one
        -- (ChannelQuestions); the call is answered when the last one is.
        CREATE UNIQUE INDEX IF NOT EXISTS tool_executions_question_scope_idx
            ON tool_executions (id, owner_user_id, conversation_id, run_id);
        CREATE TABLE IF NOT EXISTS pending_user_questions (
            conversation_id uuid NOT NULL,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            run_id uuid NOT NULL,
            tool_execution_id uuid PRIMARY KEY,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            reminder_due_at timestamp with time zone NOT NULL
                DEFAULT (clock_timestamp() + interval '900 seconds'),
            reminded_at timestamp with time zone,
            channel_answers jsonb NOT NULL DEFAULT '[]'::jsonb,
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            FOREIGN KEY (tool_execution_id, owner_user_id, conversation_id, run_id)
                REFERENCES tool_executions (id, owner_user_id, conversation_id, run_id)
                ON DELETE CASCADE,
            CHECK (reminded_at IS NULL OR reminded_at >= created_at)
        );
        CREATE INDEX IF NOT EXISTS pending_user_questions_reminder_idx
            ON pending_user_questions (reminder_due_at, conversation_id)
            WHERE reminded_at IS NULL;
        -- Owned attention pages (AttentionPages): keyset order per owner.
        CREATE INDEX IF NOT EXISTS pending_user_questions_owner_order_idx
            ON pending_user_questions (owner_user_id, created_at, tool_execution_id);

        CREATE TABLE IF NOT EXISTS harness_schema_migrations (
            name text PRIMARY KEY CHECK (
                name=btrim(name) AND char_length(name) BETWEEN 1 AND 200),
            applied_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );

        CREATE TABLE IF NOT EXISTS user_notification_events (
            id bigserial PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            run_id uuid,
            question_execution_id uuid,
            kind text NOT NULL CHECK (kind IN (
                'needs_input', 'needs_input_reminder', 'turn_completed',
                'turn_failed', 'turn_cancelled')),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            published_at timestamp with time zone,
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT user_notification_events_question_execution_fkey
            FOREIGN KEY (question_execution_id, owner_user_id, conversation_id, run_id)
                REFERENCES tool_executions (id, owner_user_id, conversation_id, run_id)
                ON DELETE CASCADE,
            CHECK ((kind IN ('needs_input', 'needs_input_reminder')) =
                   (question_execution_id IS NOT NULL))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS user_notification_events_run_kind_idx
            ON user_notification_events (run_id, kind) WHERE run_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS user_notification_events_publish_idx
            ON user_notification_events (created_at, id) WHERE published_at IS NULL;
        CREATE INDEX IF NOT EXISTS user_notification_events_owner_idx
            ON user_notification_events (owner_user_id, id DESC);

        CREATE TABLE IF NOT EXISTS web_push_subscriptions (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            endpoint text NOT NULL CHECK (
                endpoint=btrim(endpoint) AND char_length(endpoint) BETWEEN 1 AND 4096),
            p256dh text NOT NULL CHECK (
                p256dh=btrim(p256dh) AND char_length(p256dh) BETWEEN 80 AND 200),
            auth text NOT NULL CHECK (
                auth=btrim(auth) AND char_length(auth) BETWEEN 16 AND 100),
            notify_needs_input boolean NOT NULL DEFAULT TRUE,
            notify_turn_completed boolean NOT NULL DEFAULT TRUE,
            notify_turn_failed boolean NOT NULL DEFAULT TRUE,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (owner_user_id, endpoint),
            UNIQUE (id, owner_user_id)
        );
        -- One browser endpoint must never receive notifications for two Harness identities. The endpoint's
        -- current identity is routing metadata (a digest and an id, no content, no row-level security): the
        -- last account to subscribe a browser claims it, and each owner's rows deliver only under their own
        -- claim, so subscribing never touches another owner's private rows. Their superseded row is removed
        -- in their own transaction.
        CREATE TABLE IF NOT EXISTS web_push_endpoint_claims (
            endpoint_sha256 bytea PRIMARY KEY CHECK (octet_length(endpoint_sha256)=32),
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        CREATE OR REPLACE FUNCTION harness_web_push_release_claim() RETURNS trigger LANGUAGE plpgsql AS $push_release$
        BEGIN
            DELETE FROM web_push_endpoint_claims
            WHERE endpoint_sha256=sha256(convert_to(OLD.endpoint, 'UTF8')) AND owner_user_id=OLD.owner_user_id;
            RETURN OLD;
        END
        $push_release$;
        DROP TRIGGER IF EXISTS web_push_subscriptions_release_claim ON web_push_subscriptions;
        CREATE TRIGGER web_push_subscriptions_release_claim AFTER DELETE ON web_push_subscriptions
            FOR EACH ROW EXECUTE FUNCTION harness_web_push_release_claim();

        CREATE TABLE IF NOT EXISTS web_push_deliveries (
            event_id bigint NOT NULL REFERENCES user_notification_events (id) ON DELETE CASCADE,
            subscription_id uuid NOT NULL,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 5),
            next_attempt_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            delivered_at timestamp with time zone,
            abandoned_at timestamp with time zone,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 500),
            PRIMARY KEY (event_id, subscription_id),
            FOREIGN KEY (subscription_id, owner_user_id)
                REFERENCES web_push_subscriptions (id, owner_user_id) ON DELETE CASCADE,
            CHECK (NOT (delivered_at IS NOT NULL AND abandoned_at IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS web_push_deliveries_pending_idx
            ON web_push_deliveries (next_attempt_at, event_id, subscription_id)
            WHERE delivered_at IS NULL AND abandoned_at IS NULL;

        CREATE OR REPLACE FUNCTION harness_enqueue_run_notification()
        RETURNS trigger LANGUAGE plpgsql AS $function$
        DECLARE question_id uuid;
        DECLARE notification_kind text;
        BEGIN
            IF OLD.status = NEW.status OR NEW.status NOT IN
                ('succeeded', 'failed', 'cancelled') THEN
                RETURN NEW;
            END IF;
            IF NEW.status='succeeded' THEN
                SELECT tool_execution_id INTO question_id
                FROM pending_user_questions
                WHERE run_id=NEW.id AND owner_user_id=NEW.owner_user_id;
                notification_kind := CASE WHEN question_id IS NULL
                    THEN 'turn_completed' ELSE 'needs_input' END;
            ELSIF NEW.status='failed' THEN
                notification_kind := 'turn_failed';
            ELSE
                notification_kind := 'turn_cancelled';
            END IF;
            -- An agent's heartbeat stays quiet unless it has something to report: CronDelivery raises its events.
            -- cron_jobs.kind is added by a later step of the same migration (schema 63); no step before it ends a run.
            IF notification_kind <> 'needs_input' AND EXISTS (
                SELECT 1 FROM cron_jobs WHERE conversation_id=NEW.conversation_id AND kind='heartbeat') THEN
                RETURN NEW;
            END IF;
            INSERT INTO user_notification_events (
                owner_user_id, conversation_id, run_id,
                question_execution_id, kind)
            VALUES (NEW.owner_user_id, NEW.conversation_id, NEW.id,
                    question_id, notification_kind)
            ON CONFLICT (run_id, kind) WHERE run_id IS NOT NULL DO NOTHING;
            RETURN NEW;
        END
        $function$;
        DROP TRIGGER IF EXISTS runs_enqueue_user_notification ON runs;
        CREATE TRIGGER runs_enqueue_user_notification
        AFTER UPDATE OF status ON runs
        FOR EACH ROW EXECUTE FUNCTION harness_enqueue_run_notification();
        """;

    /// <summary>
    /// The serving process only verifies that the schema matches what this build expects. It holds no
    /// DDL rights: the deployment's migration job applies the schema with separate credentials.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
            await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
            await RequireSchemaVersionAsync(connection, cancellationToken);
            readiness.MarkReady();
        }
        catch (Exception exception)
        {
            readiness.MarkFailed(exception);
            if (logger.IsEnabled(LogLevel.Critical)) logger.LogCritical(exception, "Database schema verification failed");
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal const string MigrateArgument = "--migrate";

    // Bumped with any schema change that the serving code depends on.
    internal const int SchemaVersion = 78;

    internal static async Task RequireSchemaVersionAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT CASE WHEN to_regclass('harness_schema_version') IS NULL THEN NULL ELSE (SELECT version FROM harness_schema_version) END",
            connection);
        var version = await command.ExecuteScalarAsync(cancellationToken);
        if (version is not int found || found != SchemaVersion)
            throw new InvalidOperationException(
                $"The database schema version is {version ?? "absent"} but this build requires {SchemaVersion}. Run the migration job first.");
    }

    /// <summary>The deployment's migration job: the one schema path, with its own credentials.</summary>
    internal static async Task<int> RunMigrationAsync()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        await MigrateAsync(configuration, CancellationToken.None);
        Console.WriteLine($"Schema is at version {SchemaVersion}.");
        return 0;
    }

    // The oldest schema this migration converts. Schema 4 removed the code for older shapes,
    // and schema 5's steps assume schema 4's, so an older database would be stamped
    // current while still holding them.
    internal const int OldestMigratableSchemaVersion = 4;

    // A fresh schema (no version record and no tables), or one from OldestMigratableSchemaVersion up to this build's. A
    // database without a version record but with tables predates versioning; a newer one belongs to a newer build.
    private static async Task<int> ReadMigratableVersionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        // In the schema this migration creates in (the first on the search path), not one later on it. Two statements: a
        // query naming a table that exists nowhere fails when it is planned, whatever the branch.
        bool versioned, populated;
        await using (var probe = new NpgsqlCommand("""
            SELECT to_regclass(format('%I.harness_schema_version', current_schema())) IS NOT NULL,
                   to_regclass(format('%I.conversations', current_schema())) IS NOT NULL
            """, connection, transaction))
        await using (var reader = await probe.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            (versioned, populated) = (reader.GetBoolean(0), reader.GetBoolean(1));
        }
        if (!versioned && !populated) return 0; // Fresh.
        object? found = null;
        if (versioned)
        {
            await using var read = new NpgsqlCommand("SELECT version FROM harness_schema_version", connection, transaction);
            found = await read.ExecuteScalarAsync(cancellationToken);
        }
        if (found is int version && version is >= OldestMigratableSchemaVersion and <= SchemaVersion) return version;
        throw new InvalidOperationException(found is int newer && newer > SchemaVersion
            ? $"The database schema version is {newer}, newer than this build's {SchemaVersion}; nothing was migrated."
            : $"The database schema version is {(found is int older ? older : "absent")}, older than {OldestMigratableSchemaVersion}, "
              + $"which this build cannot migrate; nothing was migrated. Migrate it with a schema-{OldestMigratableSchemaVersion} release first.");
    }

    // Schema 5: a shared HTTP provider's optional credential (basic, bearer or extra headers), stored as the MCP
    // credential is (mcp_credentials): AES-256-GCM ciphertext under the operator credential key, sized alike, with no
    // plaintext column. Never part of a read model or API response. After ProviderScopeMigration, the last step that adds
    // provider columns, so a fresh schema and a migrated one have the same column order.
    internal const string ProviderCredentialSql = """
        DO $provider_credential$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = 'providers'::regclass
                AND attname = 'credential_kind' AND NOT attisdropped) THEN
                ALTER TABLE providers
                    ADD COLUMN credential_kind text NOT NULL DEFAULT 'none'
                        CONSTRAINT providers_credential_kind_check CHECK (credential_kind IN ('none', 'basic', 'bearer', 'headers')),
                    ADD COLUMN credential_ciphertext bytea
                        CONSTRAINT providers_credential_ciphertext_check CHECK (octet_length(credential_ciphertext) BETWEEN 38 AND 300000),
                    ADD CONSTRAINT providers_credential_pair_check
                        CHECK ((credential_ciphertext IS NULL) = (credential_kind = 'none'));
            END IF;
        END $provider_credential$;
        """;

    // Schema 6: the instance defaults for music and sound-effect generation (docs/providers.md#stable-audio), shared
    // services only, as every other auxiliary default: simple keys, a private row holds neither (a separate rule, so
    // schema 5's private-chat rule stays as it is), and harness_validate_provider_defaults checks their scope. After
    // ProviderCredentialSql, so a fresh schema and a migrated one have the same column order.
    internal const string AudioGenerationDefaultsSql = """
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_music_generation_provider_id uuid;
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_sound_effect_generation_provider_id uuid;
        DO $audio_defaults$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='provider_defaults'::regclass
                AND conname='provider_defaults_music_generation_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_music_generation_fkey
                    FOREIGN KEY (default_music_generation_provider_id) REFERENCES providers (id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='provider_defaults'::regclass
                AND conname='provider_defaults_sound_effect_generation_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_sound_effect_generation_fkey
                    FOREIGN KEY (default_sound_effect_generation_provider_id) REFERENCES providers (id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='provider_defaults'::regclass
                AND conname='provider_defaults_private_no_audio') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_private_no_audio CHECK (
                    owner_user_id IS NULL OR (default_music_generation_provider_id IS NULL
                        AND default_sound_effect_generation_provider_id IS NULL));
            END IF;
        END $audio_defaults$;
        """;

    // Schema 9: the llama.cpp reranker is a llama.cpp provider with Use for Reranking (ProviderUsage), not a type of its own.
    // A provider of the removed type keeps its row (id, name, base URL, model, credential, enabled state and therefore any
    // default naming it) and gains the setting; nothing else changes. The serving code knows neither the old type nor, in
    // a schema-8 build, the new setting value, hence the version.
    internal const string RerankerUseForSql = """
        UPDATE providers
        SET type = 'llama.cpp', configuration = configuration || jsonb_build_object('useFor', 'reranking')
        WHERE type = 'llama.cpp-reranker';
        """;

    // A step's duration grows with the data (schema 21 builds the message text index: 46 s per 150,000 messages measured,
    // ConversationMessageSearch), so no statement of the migration may end at Npgsql's default command timeout of 30 s,
    // which would roll the whole migration back on a database large enough. The job has no client-side limit; every
    // command created on this connection inherits that.
    internal static string MigrationConnectionString(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = 0 }.ConnectionString;

    // Serialized by one advisory lock, so a repeated job cannot interleave with another.
    private const long MigrationLockKey = 0x48524E534D494752; // "HRNSMIGR"

    internal static async Task MigrateAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var connectionString = ConfigurationValue.Required(
            configuration.GetConnectionString("PostgresMigration") ?? configuration.GetConnectionString("Postgres"),
            "ConnectionStrings:PostgresMigration");

        await using var connection = new NpgsqlConnection(MigrationConnectionString(connectionString));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var guard = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
        {
            guard.Parameters.AddWithValue("key", MigrationLockKey);
            await guard.ExecuteNonQueryAsync(cancellationToken);
        }
        var installedVersion = await ReadMigratableVersionAsync(connection, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(BootstrapSql, connection, transaction);
        var runtimeDefaults = RuntimeSettingsDefaults.FromConfiguration(configuration);
        command.Parameters.AddWithValue(
            "default_reserved_completion_tokens",
            runtimeDefaults.ReservedCompletionTokens);
        command.Parameters.AddWithValue(
            "default_foreground_exec_timeout_seconds",
            RuntimeSettingsDefaults.DefaultForegroundExecTimeoutSeconds);
        command.Parameters.AddWithValue(
            "default_background_exec_timeout_seconds",
            runtimeDefaults.BackgroundExecTimeoutSeconds);
        command.Parameters.AddWithValue(
            "default_interactive_session_limit",
            runtimeDefaults.InteractiveSessionLimit);
        command.Parameters.AddWithValue(
            "default_archive_summary_target_characters",
            runtimeDefaults.ArchiveSummaryTargetCharacters);
        command.Parameters.AddWithValue(
            "default_recent_summary_target_characters",
            runtimeDefaults.RecentSummaryTargetCharacters);

        await command.ExecuteNonQueryAsync(cancellationToken);
        await AccountSchema.ApplyAsync(connection, transaction, cancellationToken);
        await using (var ownerRuntimes = new NpgsqlCommand(OwnerRuntimeSchema.Sql, connection, transaction))
            await ownerRuntimes.ExecuteNonQueryAsync(cancellationToken);
        await using (var nativeMetadata = new NpgsqlCommand(NativeProviderMetadataSchema.Sql, connection, transaction))
            await nativeMetadata.ExecuteNonQueryAsync(cancellationToken);
        await using (var accountingTuples = new NpgsqlCommand(AccountingTupleSchema.Sql, connection, transaction))
            await accountingTuples.ExecuteNonQueryAsync(cancellationToken);
        await using (var sourceGenerations = new NpgsqlCommand(ChannelSourceGeneration.SchemaSql, connection, transaction))
            await sourceGenerations.ExecuteNonQueryAsync(cancellationToken);
        await using (var nativeAvailability = new NpgsqlCommand(ChannelNativeAvailabilitySchema.Sql, connection, transaction))
            await nativeAvailability.ExecuteNonQueryAsync(cancellationToken);
        await using (var channelRoutes = new NpgsqlCommand(ChannelRouteSchema.Sql, connection, transaction))
            await channelRoutes.ExecuteNonQueryAsync(cancellationToken);
        await using (var attachmentRetirements = new NpgsqlCommand(ManagedAttachmentRetirements.SchemaSql, connection, transaction))
            await attachmentRetirements.ExecuteNonQueryAsync(cancellationToken);
        await using (var startupIndexes = new NpgsqlCommand(StartupIndexSchema.Sql, connection, transaction))
            await startupIndexes.ExecuteNonQueryAsync(cancellationToken);
        await using (var skillProvider = new NpgsqlCommand(SkillLearningProviderMigrationSql, connection, transaction))
            await skillProvider.ExecuteNonQueryAsync(cancellationToken);
        await using (var stepLimit = new NpgsqlCommand(RunStepLimit.SchemaSql, connection, transaction))
            await stepLimit.ExecuteNonQueryAsync(cancellationToken);
        await using (var steering = new NpgsqlCommand(RunSteeringStore.SchemaSql, connection, transaction))
            await steering.ExecuteNonQueryAsync(cancellationToken);
        await using (var subagents = new NpgsqlCommand(SubagentStore.SchemaSql, connection, transaction))
            await subagents.ExecuteNonQueryAsync(cancellationToken);
        await ExecutionScopes.MigrateAsync(connection, transaction, cancellationToken);
        await using (var maintenanceFailures = new NpgsqlCommand(ConversationMaintenanceFailures.SchemaSql, connection, transaction))
            await maintenanceFailures.ExecuteNonQueryAsync(cancellationToken);
        await using (var memoryIndex = new NpgsqlCommand(MemoryIndexSchema.Sql, connection, transaction))
            await memoryIndex.ExecuteNonQueryAsync(cancellationToken);
        await using (var subagentScopes = new NpgsqlCommand("""
            DO $subagent_scope$ BEGIN
                IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='subagent_tasks'::regclass
                    AND conname='subagent_tasks_parent_scope_fk') THEN
                    ALTER TABLE subagent_tasks ADD CONSTRAINT subagent_tasks_parent_scope_fk
                        FOREIGN KEY(parent_execution_scope_id,owner_user_id,parent_conversation_id)
                        REFERENCES execution_scopes(id,owner_user_id,conversation_id) ON DELETE CASCADE;
                END IF;
            END $subagent_scope$;
            """, connection, transaction))
            await subagentScopes.ExecuteNonQueryAsync(cancellationToken);
        await using (var contextInjections = new NpgsqlCommand(ContextInjectionStore.SchemaSql, connection, transaction))
            await contextInjections.ExecuteNonQueryAsync(cancellationToken);
        await using (var visibility = new NpgsqlCommand(TranscriptVisibility.SchemaSql, connection, transaction))
            await visibility.ExecuteNonQueryAsync(cancellationToken);
        await DenyRuleStore.MigrateAsync(connection, transaction, cancellationToken);
        foreach (var schema in new[] { SkillStore.SchemaSql, SkillContextSession.SchemaSql, RuntimeStatusFrames.SchemaSql, ToolResultNotes.SchemaSql, NodeFrames.SchemaSql, ProjectInstructions.SchemaSql, SkillLearningStore.SchemaSql, MemoryWikiEnhancements.SchemaSql, CodingSchema.SchemaSql, UpstreamStore.SchemaSql, CodingSchema.UpstreamForeignKeysSql, SideQuestionService.SchemaSql, LanguagePackStore.SchemaSql, McpSchema.SchemaSql, ChannelVoiceCoalescing.SchemaSql, ProjectDiagnosticsStore.SchemaSql, CompactedHistoryPayload.SchemaSql, ChannelVoiceActivityLog.SchemaSql, ChannelKnownNames.SchemaSql, CompanionSchema.SchemaSql, SshSchema.SchemaSql, ChannelToolSwitches.SchemaSql })
        {
            await using var skillSchema = new NpgsqlCommand(schema, connection, transaction);
            await skillSchema.ExecuteNonQueryAsync(cancellationToken);
        }
        await RemoteRoots.MigrateAsync(connection, transaction, cancellationToken);
        await CommandTemplateStore.MigrateAsync(connection, transaction, cancellationToken);
        // Schema 59: the goal ledger goes (LegacyGoalLedgerSchema); a fresh database (0) never had one. Before
        // ProviderScopeMigration, which completes it.
        if (installedVersion is > 0 and < 59)
        {
            await using var goalLedger = new NpgsqlCommand(LegacyGoalLedgerSchema.RemoveSql, connection, transaction);
            await goalLedger.ExecuteNonQueryAsync(cancellationToken);
        }
        await ProviderScopeMigration.ApplyAsync(connection, transaction, cancellationToken);
        await using (var providerCredential = new NpgsqlCommand(ProviderCredentialSql, connection, transaction))
            await providerCredential.ExecuteNonQueryAsync(cancellationToken);
        await using (var audioDefaults = new NpgsqlCommand(AudioGenerationDefaultsSql, connection, transaction))
            await audioDefaults.ExecuteNonQueryAsync(cancellationToken);
        // Schema 7: runs paused for a provider outage and the outage schedule (ProviderOutage.cs). After the audio
        // defaults, so a fresh schema and a migrated one have the same column order.
        await using (var providerOutages = new NpgsqlCommand(RunProviderPauseStore.SchemaSql, connection, transaction))
            await providerOutages.ExecuteNonQueryAsync(cancellationToken);
        // Schema 8: active memory (ActiveMemorySchema), after schema 7's step for the same reason.
        await using (var activeMemory = new NpgsqlCommand(ActiveMemorySchema.Sql + ActiveMemorySchema.OwnersWithPassageJobsSql, connection, transaction))
            await activeMemory.ExecuteNonQueryAsync(cancellationToken);
        // Schema 9: before the instance import, whose Use for backfill then finds the converted rows already set.
        await using (var rerankerUseFor = new NpgsqlCommand(RerankerUseForSql, connection, transaction))
            await rerankerUseFor.ExecuteNonQueryAsync(cancellationToken);
        // Schema 10: user feedback (FeedbackSchema), after schema 9's step for the same column-order reason.
        await using (var feedback = new NpgsqlCommand(FeedbackSchema.Sql, connection, transaction))
            await feedback.ExecuteNonQueryAsync(cancellationToken);
        // Schema 11: subagent teams (SubagentSchema), after schema 10's step for the same column-order reason.
        await using (var teams = new NpgsqlCommand(SubagentSchema.Sql, connection, transaction))
            await teams.ExecuteNonQueryAsync(cancellationToken);
        // Schema 12: memory lookups in multi-user channels (MultiUserMemoryLookups), after schema 11's step likewise.
        await using (var memoryLookups = new NpgsqlCommand(MultiUserMemoryLookups.SchemaSql, connection, transaction))
            await memoryLookups.ExecuteNonQueryAsync(cancellationToken);
        // Schema 13: siblings, the board, budgets and nesting (SubagentSchema.NestingSql), after schema 12's step.
        await using (var nesting = new NpgsqlCommand(SubagentSchema.NestingSql, connection, transaction))
            await nesting.ExecuteNonQueryAsync(cancellationToken);
        // Schema 14: isolated worktree members (SubagentWorktreeSchema), after schema 13's step.
        await using (var worktreeMembers = new NpgsqlCommand(SubagentWorktreeSchema.Sql, connection, transaction))
            await worktreeMembers.ExecuteNonQueryAsync(cancellationToken);
        // Schema 15: members' job notices stay with the member (SubagentSchema.MemberJobNoticesSql), after schema 14's step.
        await using (var memberJobNotices = new NpgsqlCommand(SubagentSchema.MemberJobNoticesSql, connection, transaction))
            await memberJobNotices.ExecuteNonQueryAsync(cancellationToken);
        // Schema 16: a voice binding's own stop words (ChannelVoiceStopWord.SchemaSql), after schema 15's step.
        await using (var voiceStopPhrases = new NpgsqlCommand(ChannelVoiceStopWord.SchemaSql, connection, transaction))
            await voiceStopPhrases.ExecuteNonQueryAsync(cancellationToken);
        // Schema 17: the name requirement on group text bindings, carried context and dismissed failures
        // (ChannelAddressedTurns.SchemaSql), after schema 16's step.
        await using (var addressedTurns = new NpgsqlCommand(ChannelAddressedTurns.SchemaSql, connection, transaction))
            await addressedTurns.ExecuteNonQueryAsync(cancellationToken);
        // Schema 18: cron jobs can pause, follow a calendar schedule and deliver results to their origin
        // (CronJobFeaturesSchema.SchemaSql), after schema 17's step.
        await using (var cronFeatures = new NpgsqlCommand(CronJobFeaturesSchema.SchemaSql, connection, transaction))
            await cronFeatures.ExecuteNonQueryAsync(cancellationToken);
        // Schema 19: a requested active memory calibration (ActiveMemoryCalibrationRequestSchema.Sql), after schema 18's step.
        await using (var calibrationRequest = new NpgsqlCommand(ActiveMemoryCalibrationRequestSchema.Sql, connection, transaction))
            await calibrationRequest.ExecuteNonQueryAsync(cancellationToken);
        // Schema 20: a sync or milestone checkpoint may have no run (CodingSchema.RunlessCheckpointsSql), after schema 19's step.
        await using (var runlessCheckpoints = new NpgsqlCommand(CodingSchema.RunlessCheckpointsSql, connection, transaction))
            await runlessCheckpoints.ExecuteNonQueryAsync(cancellationToken);
        // Schema 21, one step after schema 20's: a conversation's creation time and the conversation list notices
        // (ConversationDirectory.SchemaSql), the message text index (ConversationMessageSearch.SchemaSql), and the
        // server-side message queue (RunSteeringStore.QueueSchemaSql).
        await using (var schemaTwentyOne = new NpgsqlCommand(
            ConversationDirectory.SchemaSql + ConversationMessageSearch.SchemaSql + RunSteeringStore.QueueSchemaSql, connection, transaction))
            await schemaTwentyOne.ExecuteNonQueryAsync(cancellationToken);
        // Schema 22: the Accounts list's last sign-in read (AccountSchema.LastSignInIndexSql), after schema 21's step.
        await using (var lastSignIn = new NpgsqlCommand(AccountSchema.LastSignInIndexSql, connection, transaction))
            await lastSignIn.ExecuteNonQueryAsync(cancellationToken);
        // Schema 23: per-account MCP credentials (McpSchema.PerAccountCredentialsSql), after schema 22's step.
        await using (var mcpAccountCredentials = new NpgsqlCommand(McpSchema.PerAccountCredentialsSql, connection, transaction))
            await mcpAccountCredentials.ExecuteNonQueryAsync(cancellationToken);
        // Schema 24: when the agent was told of the user's own sync or milestone (CodingSchema.NotedCheckpointsSql), after schema 23's step.
        await using (var notedCheckpoints = new NpgsqlCommand(CodingSchema.NotedCheckpointsSql, connection, transaction))
            await notedCheckpoints.ExecuteNonQueryAsync(cancellationToken);
        // Schema 25: a new run is announced to the owner's open pages (ConversationDirectory.ActivitySchemaSql), after schema 24's step.
        await using (var runActivity = new NpgsqlCommand(ConversationDirectory.ActivitySchemaSql, connection, transaction))
            await runActivity.ExecuteNonQueryAsync(cancellationToken);
        // Schema 26: a binding's channel name as the channel last listed it (ChannelBindingNames.SchemaSql), after schema 25's step.
        await using (var channelNames = new NpgsqlCommand(ChannelBindingNames.SchemaSql, connection, transaction))
            await channelNames.ExecuteNonQueryAsync(cancellationToken);
        // Schema 27: skills the owner writes and skills attached to a message (SkillStore.UserSkillsSchemaSql), after schema 26's step.
        await using (var userSkills = new NpgsqlCommand(SkillStore.UserSkillsSchemaSql, connection, transaction))
            await userSkills.ExecuteNonQueryAsync(cancellationToken);
        // Schema 28: the skills a turn's request sent (SkillStore.RequestSkillsSchemaSql) and a binding's last channel-name
        // miss (ChannelBindingNames.MissSchemaSql), after schema 27's step.
        await using (var schemaTwentyEight = new NpgsqlCommand(
            SkillStore.RequestSkillsSchemaSql + ChannelBindingNames.MissSchemaSql, connection, transaction))
            await schemaTwentyEight.ExecuteNonQueryAsync(cancellationToken);
        // Schema 29: skill outcomes (SkillOutcomeStore.SchemaSql: procedure signatures, aliases, uses and their reviews,
        // observations, owner verdicts, the curator's state and events), after schema 28's step.
        await using (var skillOutcomes = new NpgsqlCommand(SkillOutcomeStore.SchemaSql, connection, transaction))
            await skillOutcomes.ExecuteNonQueryAsync(cancellationToken);
        // Schemas 30 and 31: Dreaming's stages, one memory review and then the skill review (DreamStagesSchema.SchemaSql;
        // it converts a schema-29 or schema-30 database in one step), after schema 29's step.
        await using (var dreamStages = new NpgsqlCommand(DreamStagesSchema.SchemaSql, connection, transaction))
            await dreamStages.ExecuteNonQueryAsync(cancellationToken);
        // Schema 32: a cron job can deliver to a chosen channel binding (CronJobFeaturesSchema.DeliveryBindingSql), after schema 31's step.
        await using (var cronBinding = new NpgsqlCommand(CronJobFeaturesSchema.DeliveryBindingSql, connection, transaction))
            await cronBinding.ExecuteNonQueryAsync(cancellationToken);
        // Schema 33: the instance's eBay keyset (EbaySettingsStore.SchemaSql), after schema 32's step.
        await using (var ebaySettings = new NpgsqlCommand(EbaySettingsStore.SchemaSql, connection, transaction))
            await ebaySettings.ExecuteNonQueryAsync(cancellationToken);
        // Schema 34: the memory-lookup rule judges a subagent member by its team's root conversation
        // (MultiUserMemoryLookups.TeamRootSql), after schema 33's step.
        await using (var lookupTeamRoot = new NpgsqlCommand(MultiUserMemoryLookups.TeamRootSql, connection, transaction))
            await lookupTeamRoot.ExecuteNonQueryAsync(cancellationToken);
        // Schemas 35–39 supplied the score, threshold, roster, retirement and detail read by the final import.
        // Once removed, the legacy schema must never be recreated by a repeated migration.
        if (installedVersion < 52)
        {
            await using var legacyChatter = new NpgsqlCommand(LegacyChannelAddresseeSchema.ScoresSql
                + LegacyChannelAdmissionSchema.AudienceThresholdSql + LegacyChannelAddresseeSchema.RosterSql
                + LegacyChannelAddresseeSchema.RetireSql + LegacyChannelAdmissionSchema.AudienceDetailSql, connection, transaction);
            await legacyChatter.ExecuteNonQueryAsync(cancellationToken);
        }
        // Schema 40: an agent's gender (AgentGender.SchemaSql), after schema 39's step.
        await using (var agentGender = new NpgsqlCommand(AgentGender.SchemaSql, connection, transaction))
            await agentGender.ExecuteNonQueryAsync(cancellationToken);
        // Schema 41: Wiki page history (MemoryWikiHistory.SchemaSql) and an account's Cloak user id
        // (AccountCloakIdentity.SchemaSql), after schema 40's step.
        await using (var wikiHistory = new NpgsqlCommand(MemoryWikiHistory.SchemaSql + AccountCloakIdentity.SchemaSql, connection, transaction))
            await wikiHistory.ExecuteNonQueryAsync(cancellationToken);
        // Schema 42: Dream nominations with evidence provenance and authority, and the curator's change stage
        // (MemoryNominationSchema.SchemaSql), after schema 41's step.
        await using (var nominations = new NpgsqlCommand(MemoryNominationSchema.SchemaSql, connection, transaction))
            await nominations.ExecuteNonQueryAsync(cancellationToken);
        // Schema 43: per-block Wiki provenance (MemoryWikiProvenance.SchemaSql), after schema 42's step.
        await using (var provenance = new NpgsqlCommand(MemoryWikiProvenance.SchemaSql, connection, transaction))
            await provenance.ExecuteNonQueryAsync(cancellationToken);
        // Schema 44: Dream narrows by measured tokens (DreamSizing.SchemaSql), after schema 43's step.
        await using (var dreamSizing = new NpgsqlCommand(DreamSizing.SchemaSql, connection, transaction))
            await dreamSizing.ExecuteNonQueryAsync(cancellationToken);
        // Schema 45: Dream chunk attempts for the self-tuning start budget (DreamSelfTuning.SchemaSql), after schema 44's step.
        await using (var dreamAttempts = new NpgsqlCommand(DreamSelfTuning.SchemaSql, connection, transaction))
            await dreamAttempts.ExecuteNonQueryAsync(cancellationToken);
        // Schema 46: a legacy chatter score keeps only the live decision.
        if (installedVersion < 52)
        {
            await using var liveOnlyScores = new NpgsqlCommand(LegacyChannelAddresseeSchema.LiveOnlySql, connection, transaction);
            await liveOnlyScores.ExecuteNonQueryAsync(cancellationToken);
        }
        // Schema 47: a team wait may name the members it waits for (SubagentSchema.WaitMembersSql), after schema 46's step.
        await using (var waitMembers = new NpgsqlCommand(SubagentSchema.WaitMembersSql, connection, transaction))
            await waitMembers.ExecuteNonQueryAsync(cancellationToken);
        // Schema 48: store the overlap reported by the bridge with the voice inbox receipt.
        await using (var voiceOverlap = new NpgsqlCommand(ChannelInboxStore.VoiceOverlapSchemaSql, connection, transaction))
            await voiceOverlap.ExecuteNonQueryAsync(cancellationToken);
        // Schemas 49–50 introduced separate voice decisions and SHA-256 scorer identities.
        if (installedVersion < 52)
        {
            await using var legacySidechat = new NpgsqlCommand(LegacyChannelAdmissionSchema.VoiceScoresSql
                + LegacyChannelAdmissionSchema.WeightDigestSql, connection, transaction);
            await legacySidechat.ExecuteNonQueryAsync(cancellationToken);
        }
        // Schema 51: retain the detected speech length of the original receipt.
        await using (var voiceSpeech = new NpgsqlCommand(ChannelInboxStore.VoiceSpeechSchemaSql, connection, transaction))
            await voiceSpeech.ExecuteNonQueryAsync(cancellationToken);
        // Schema 52: import decisions and binding enablement once, then drop the superseded model storage.
        if (installedVersion < 52)
        {
            await using var modelCutover = new NpgsqlCommand(LegacyChannelAdmissionSchema.SourceRetirementSql
                + SidechatSchema.RemoveAudienceSql, connection, transaction);
            await modelCutover.ExecuteNonQueryAsync(cancellationToken);
        }
        // Schema 53: private voice devices and deferred work bound to the authority that started it.
        await using (var voiceDevices = new NpgsqlCommand(
            EsphomeVoiceStore.SchemaSql + ActiveMemoryCalibrationRequestSchema.VoiceDevicesSql
                + EsphomeVoiceLineage.SchemaSql, connection, transaction))
            await voiceDevices.ExecuteNonQueryAsync(cancellationToken);
        // Deployed schema 54 preserves pre-playback evidence. A separate 54 build added listening settings
        // without that evidence or the private-conversation fence, so detect the completed migration by its column.
        await using (var voiceEvidence = new NpgsqlCommand($$"""
            DO $voice_evidence_migration$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='channel_inbound_events'::regclass
                    AND attname='voice_unstarted_outbox_id' AND NOT attisdropped) THEN
                    EXECUTE $voice_evidence_ddl$
            {{ChannelInboxStore.VoiceUnstartedOutboxSchemaSql}}
            {{EsphomeVoiceStore.FenceIneligibleBindingsSql}}
                    $voice_evidence_ddl$;
                END IF;
            END $voice_evidence_migration$;
            """, connection, transaction))
        {
            await voiceEvidence.ExecuteNonQueryAsync(cancellationToken);
        }
        // Schema 55: converge both earlier schemas without changing an existing device's listening mode.
        await using (var voiceListening = new NpgsqlCommand(EsphomeVoiceStore.ListeningModeSql
            + EsphomeVoiceStore.EndSilenceSql, connection, transaction))
            await voiceListening.ExecuteNonQueryAsync(cancellationToken);
        // Schema 56: provider usage statistics (ProviderCallSchema), after schema 55's step.
        await using (var providerCalls = new NpgsqlCommand(ProviderCallSchema.Sql, connection, transaction))
            await providerCalls.ExecuteNonQueryAsync(cancellationToken);
        // Schema 57: when each reply was actually heard to stop, for Sidechat continuations (docs/channels.md).
        await using (var heardPlayback = new NpgsqlCommand(ChannelReplySceneReader.HeardPlaybackSchemaSql, connection, transaction))
            await heardPlayback.ExecuteNonQueryAsync(cancellationToken);
        // Schema 58: a voice utterance's emphasis markup beside its plain transcript (docs/channels.md#voice-emphasis).
        await using (var contentMarkup = new NpgsqlCommand(SpeechEmphasisMarkup.SchemaSql, connection, transaction))
            await contentMarkup.ExecuteNonQueryAsync(cancellationToken);
        // Schema 59: the task ledger (TaskLedgerStore.SchemaSql), after schema 58's step; schema 78 changed who has it.
        await using (var taskLedger = new NpgsqlCommand(TaskLedgerStore.SchemaSql, connection, transaction))
            await taskLedger.ExecuteNonQueryAsync(cancellationToken);
        // Schema 61: a coding conversation that began as a chat (ProjectFromConversation.SchemaSql), after schema 60's step.
        await using (var movedChats = new NpgsqlCommand(ProjectFromConversation.SchemaSql, connection, transaction))
            await movedChats.ExecuteNonQueryAsync(cancellationToken);
        // Schema 62: where in its run each later input was sent (DeliveredInput.SchemaSql), after schema 61's step.
        await using (var deliveredInputs = new NpgsqlCommand(DeliveredInput.SchemaSql, connection, transaction))
            await deliveredInputs.ExecuteNonQueryAsync(cancellationToken);
        // Schema 63: the revision of a conversation's MCP selection (McpSchema.SelectionRevisionSql), after schema 62's step.
        await using (var mcpSelectionRevision = new NpgsqlCommand(McpSchema.SelectionRevisionSql, connection, transaction))
            await mcpSelectionRevision.ExecuteNonQueryAsync(cancellationToken);
        // Schema 63: an agent's heartbeat (CronJobFeaturesSchema.HeartbeatSql), after schema 62's step.
        await using (var heartbeat = new NpgsqlCommand(CronJobFeaturesSchema.HeartbeatSql, connection, transaction))
            await heartbeat.ExecuteNonQueryAsync(cancellationToken);
        // Schema 63: automatic subagent activity limits (SubagentSettings.AutomaticLimitsSchemaSql), after schema 62's step.
        await using (var automaticLimits = new NpgsqlCommand(SubagentSettings.AutomaticLimitsSchemaSql, connection, transaction))
            await automaticLimits.ExecuteNonQueryAsync(cancellationToken);
        // Schema 63: running commands moved to the background, by the user or an agent's setting (ForegroundCommands.SchemaSql).
        await using (var movedCommands = new NpgsqlCommand(ForegroundCommands.SchemaSql, connection, transaction))
            await movedCommands.ExecuteNonQueryAsync(cancellationToken);
        // Schema 63: the goal of a conversation (ConversationGoals.SchemaSql), after the runs and execution scopes it watches.
        await using (var goals = new NpgsqlCommand(ConversationGoals.SchemaSql, connection, transaction))
            await goals.ExecuteNonQueryAsync(cancellationToken);
        // Schema 64: devices of subagents and projects (CompanionSchema.TeamAndProjectDevicesSql), after schema 63's steps.
        await using (var teamAndProjectDevices = new NpgsqlCommand(CompanionSchema.TeamAndProjectDevicesSql, connection, transaction))
            await teamAndProjectDevices.ExecuteNonQueryAsync(cancellationToken);
        // Schema 64: what reached the agent during a run as messages of their own in the transcript (DeliveredMessages.SchemaSql),
        // after the steering, channel and wake tables that its first run reads.
        // Its second part finds the passes that summarized tool results, for their place in the transcript.
        await using (var transcriptEvents = new NpgsqlCommand(DeliveredMessages.SchemaSql + ConversationCompactionResponse.SchemaSql, connection, transaction))
            await transcriptEvents.ExecuteNonQueryAsync(cancellationToken);
        // Schema 64: the user's number of subagents, of an agent and of a conversation (SubagentNumber.SchemaSql).
        await using (var subagentNumber = new NpgsqlCommand(SubagentNumber.SchemaSql, connection, transaction))
            await subagentNumber.ExecuteNonQueryAsync(cancellationToken);
        // Schema 64: a subagent waits for its command that moved to the background (SubagentSchema.MovedCommandWaitSql), after schema 63's steps.
        await using (var movedCommandWait = new NpgsqlCommand(SubagentSchema.MovedCommandWaitSql, connection, transaction))
            await movedCommandWait.ExecuteNonQueryAsync(cancellationToken);
        // Schema 65: page text without request fields (MemoryWikiWording), after the page history and consolidation state it keeps.
        await using (var wordingCause = new NpgsqlCommand(MemoryWikiHistory.WordingCauseSql, connection, transaction))
            await wordingCause.ExecuteNonQueryAsync(cancellationToken);
        if (installedVersion is > 0 and < 65)
            await MemoryWikiWording.CleanStoredPagesAsync(connection, transaction, cancellationToken);
        // Schema 66: a conversation can have several unanswered questions (PendingUserQuestionStore.SchemaSql).
        await using (var openQuestions = new NpgsqlCommand(PendingUserQuestionStore.SchemaSql, connection, transaction))
            await openQuestions.ExecuteNonQueryAsync(cancellationToken);
        // Schema 67: branches of conversations (ConversationBranchSchema), after the tables they copy and the triggers it narrows.
        await using (var branches = new NpgsqlCommand(ConversationBranchSchema.Sql, connection, transaction))
            await branches.ExecuteNonQueryAsync(cancellationToken);
        // Schema 68: jobs that a turn ended to wait for (ForegroundCommands.YieldSchemaSql), after schema 63's exec_jobs.moved.
        await using (var yieldedJobs = new NpgsqlCommand(ForegroundCommands.YieldSchemaSql, connection, transaction))
            await yieldedJobs.ExecuteNonQueryAsync(cancellationToken);
        // Schema 69: the search by words in an owner's own messages (MessageWordSearch.SchemaSql), after its text index.
        await using (var wordSearch = new NpgsqlCommand(RowLevelSecurity.CurrentOwnerSql + MessageWordSearch.SchemaSql, connection, transaction))
            await wordSearch.ExecuteNonQueryAsync(cancellationToken);
        // Schema 70: the indexes of what background work looks for, after the channel tables, and tables that give back unused space.
        await using (var backgroundWork = new NpgsqlCommand(BackgroundWorkSchema.Sql + BackgroundWorkSchema.ShrinkSql, connection, transaction))
            await backgroundWork.ExecuteNonQueryAsync(cancellationToken);
        // Schema 71: the checkpoints of a branched project conversation (ConversationBranchSchema.CheckpointsSql), after the coding tables.
        await using (var branchedCheckpoints = new NpgsqlCommand(ConversationBranchSchema.CheckpointsSql, connection, transaction))
            await branchedCheckpoints.ExecuteNonQueryAsync(cancellationToken);
        // Schema 73: a person's Stop ends one conversation's work and leaves its subagents (ConversationStop.SchemaSql), after the
        // team functions of earlier steps, which it replaces.
        await using (var conversationStop = new NpgsqlCommand(ConversationStop.SchemaSql, connection, transaction))
            await conversationStop.ExecuteNonQueryAsync(cancellationToken);
        // Schema 76: a person's own order of the chats, the projects and a project's conversations (ListOrder.SchemaSql).
        await using (var listOrder = new NpgsqlCommand(ListOrder.SchemaSql, connection, transaction))
            await listOrder.ExecuteNonQueryAsync(cancellationToken);
        // Schema 78: the task ledger of every conversation (TaskLedgerStore.SchemaSql, ConversationGoals.SchemaSql).
        if (installedVersion is > 0 and < 78)
            await using (var withoutLedger = new NpgsqlCommand(TaskLedgerStore.WithoutLedgerSql, connection, transaction))
                await withoutLedger.ExecuteNonQueryAsync(cancellationToken);
        // The MCP routines read tables other module schemas create, so they follow them.
        await using (var mcpRoutines = new NpgsqlCommand(McpSchema.RoutinesSql, connection, transaction))
            await mcpRoutines.ExecuteNonQueryAsync(cancellationToken);
        // Schema 75: providers used for several purposes (ProviderUsage.SchemaSql), before the import gives a row without the setting one.
        await using (var providerPurposes = new NpgsqlCommand(ProviderUsage.SchemaSql, connection, transaction))
            await providerPurposes.ExecuteNonQueryAsync(cancellationToken);
        await ProviderRegistryStore.ImportInstanceConfigurationAsync(connection, transaction, configuration, cancellationToken);
        await using (var version = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS harness_schema_version (
                singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
                version integer NOT NULL
            );
            INSERT INTO harness_schema_version (singleton, version) VALUES (TRUE, @version)
            ON CONFLICT (singleton) DO UPDATE SET version = EXCLUDED.version;
            """, connection, transaction))
        {
            version.Parameters.AddWithValue("version", SchemaVersion);
            await version.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var projections = new NpgsqlCommand(SystemProjections.Sql, connection, transaction))
            await projections.ExecuteNonQueryAsync(cancellationToken);
        await RowLevelSecurity.ApplyAsync(connection, transaction, configuration, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}

internal sealed class DatabaseInitializationReadiness
{
    private readonly TaskCompletionSource _ready = new(
        TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task WaitAsync(CancellationToken cancellationToken) =>
        _ready.Task.WaitAsync(cancellationToken);

    internal void MarkReady() => _ready.TrySetResult();

    internal void MarkFailed(Exception exception) => _ready.TrySetException(exception);
}
